using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Services;
using QuantityTracker.Core.Simulation;
using QuantityTracker.DeviceInput;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Desktop.ViewModels;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Central;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Repositories;
using QuantityTracker.Infrastructure.Services;
using Serilog;

namespace QuantityTracker.Desktop;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private ServiceProvider? _services;
    private DispatcherTimer? _retentionTimer;

    public static bool IsSimulation { get; private set; }
    public static AppPaths Paths { get; private set; } = null!;
    public static IServiceProvider Services => ((App)Current)._services!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown; // until the main window is shown

        var args = e.Args;
        IsSimulation = args.Any(a => a.Equals("--simulation", StringComparison.OrdinalIgnoreCase));
        var dataDirIdx = Array.FindIndex(args, a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase));
        var dataDir = dataDirIdx >= 0 && dataDirIdx + 1 < args.Length ? args[dataDirIdx + 1] : null;

        // One instance per mode: two processes would both capture Raw Input and contend for the database.
        _singleInstance = new Mutex(true, IsSimulation ? @"Local\QuantityTracker.Simulation" : @"Local\QuantityTracker.Production", out var isNew);
        if (!isNew)
        {
            MessageBox.Show("Quantity Control Center is already running.", "Quantity Control Center", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        Paths = AppPaths.Create(dataDir, IsSimulation);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.WithProperty("Mode", IsSimulation ? "Simulation" : "Production")
            .WriteTo.File(System.IO.Path.Combine(Paths.LogDir, IsSimulation ? "simulation-.log" : "quantitytracker-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 60,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        Log.Information("Starting Quantity Control Center {Version} ({Mode}); data root {Root}",
            typeof(App).Assembly.GetName().Version, IsSimulation ? "Simulation" : "Production", Paths.Root);

        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Error(ev.Exception, "Unhandled UI exception");
            MessageBox.Show($"An unexpected error occurred:\n\n{ev.Exception.Message}\n\nThe error was logged. Input capture continues.", "Quantity Control Center",
                MessageBoxButton.OK, MessageBoxImage.Error);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log.Fatal(ev.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            Log.Error(ev.Exception, "Unobserved task exception");
            ev.SetObserved();
        };

        try
        {
            var restoredFrom = BackupService.ApplyPendingRestore(Paths);
            if (restoredFrom is not null) Log.Warning("Applied staged database restore; previous database kept at {Path}", restoredFrom);

            _services = ConfigureServices();
            await DatabaseInitializer.InitializeAsync(_services.GetRequiredService<AppDbContextFactory>());
            var settings = _services.GetRequiredService<ISettingsService>();
            await settings.LoadAsync();
            ThemeService.Apply(settings.Current.Theme);
            // A trade is always open: make sure one exists before the first entry or the Live trade screen needs it.
            await _services.GetRequiredService<ITradeService>().GetOpenAsync();

            if (IsSimulation)
            {
                var regs = await _services.GetRequiredService<IDeviceRepository>().GetAllAsync();
                _services.GetRequiredService<SimulationService>().RestoreVirtualHardware(regs);
            }

            var pipeline = _services.GetRequiredService<InputPipeline>();
            try
            {
                await pipeline.StartAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Input capture failed to start");
                MessageBox.Show($"Keyboard input capture could not be started:\n\n{ex.Message}\n\nThe dashboard will open, but no numpad entries will be recorded until this is resolved. See Diagnostics.",
                    "Quantity Control Center", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            try
            {
                _services.GetRequiredService<CentralSyncService>().Start();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Station sync could not start; entries are still recorded and wait in the outbox");
            }

            var retention = _services.GetRequiredService<RetentionService>();
            _ = retention.ApplyAsync();
            _retentionTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            _retentionTimer.Tick += (_, _) => _ = retention.ApplyAsync();
            _retentionTimer.Start();

            var window = new MainWindow { DataContext = _services.GetRequiredService<MainViewModel>() };
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Start-up failed");
            MessageBox.Show($"Quantity Control Center could not start:\n\n{ex.Message}\n\nLog folder: {Paths.LogDir}", "Quantity Control Center",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private ServiceProvider ConfigureServices()
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.ClearProviders().AddSerilog(dispose: false));

        s.AddSingleton(Paths);
        s.AddSingleton(new RuntimeContext(IsSimulation, Environment.UserName));
        s.AddSingleton<IClock, SystemClock>();
        s.AddSingleton<AppEvents>();

        // Data
        s.AddSingleton(new AppDbContextFactory(Paths.DatabasePath));
        s.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext>>(sp => sp.GetRequiredService<AppDbContextFactory>());
        s.AddSingleton<DbWriteQueue>();
        s.AddSingleton<IDeviceRepository, DeviceRepository>();
        s.AddSingleton<ISubmissionRepository, SubmissionRepository>();
        s.AddSingleton<ISettingsService, SettingsService>();
        s.AddSingleton<IOperatorService, OperatorService>();
        s.AddSingleton<IReportingService, ReportingService>();
        s.AddSingleton<ITradeService, TradeService>();
        s.AddSingleton<CsvExporter>();
        s.AddSingleton<BackupService>();
        s.AddSingleton<RetentionService>();

        // Multi-site (QTC-CR-003): station registration and the outbox sync. A PC that is not registered works on its own.
        s.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        s.AddSingleton(sp => new StationConfigStore(
            System.IO.Path.Combine(Paths.DataDir, IsSimulation ? "station.simulation.json" : "station.json"), sp.GetRequiredService<ISecretProtector>()));
        s.AddSingleton<IStationMode>(sp => sp.GetRequiredService<StationConfigStore>());
        s.AddSingleton<QuantityTracker.StationSync.IOutboxStore, SqliteOutboxStore>();
        s.AddSingleton<CentralSyncService>();
        s.AddSingleton<EarlierEntriesImporter>();
        s.AddSingleton(sp => new AdminConnectionStore(
            System.IO.Path.Combine(Paths.DataDir, IsSimulation ? "central-admin.simulation.json" : "central-admin.json"), sp.GetRequiredService<ISecretProtector>()));

        // Input
        if (IsSimulation)
        {
            s.AddSingleton<SimulatedKeyboardSource>();
            s.AddSingleton<IKeyboardInputSource>(sp => sp.GetRequiredService<SimulatedKeyboardSource>());
            s.AddSingleton<IDeviceDiscoveryService>(sp => sp.GetRequiredService<SimulatedKeyboardSource>());
            s.AddSingleton<SimulationService>();
        }
        else
        {
            s.AddSingleton<IUsbTopologyResolver, UsbTopologyResolver>();
            s.AddSingleton<IDeviceDiscoveryService, DeviceDiscoveryService>();
            s.AddSingleton<IRawInputService, RawInputService>();
            s.AddSingleton<IKeyboardInputSource>(sp => sp.GetRequiredService<IRawInputService>());
        }
        s.AddSingleton<IInputBufferManager, InputBufferManager>();
        s.AddSingleton<ISubmissionService, SubmissionService>();
        s.AddSingleton<IDeviceMappingService, DeviceMappingService>();
        s.AddSingleton<InputPipeline>();

        // UI
        s.AddSingleton<DashboardViewModel>();
        s.AddSingleton<TradesViewModel>();
        s.AddSingleton<StatsViewModel>();
        s.AddSingleton<DevicesViewModel>();
        s.AddSingleton<HistoryViewModel>();
        s.AddSingleton<OperatorsViewModel>();
        s.AddSingleton<ReportsViewModel>();
        s.AddSingleton<DeviceConfigViewModel>();
        s.AddSingleton<DiagnosticsViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<CentralViewModel>();
        s.AddSingleton<AdminViewModel>();
        if (IsSimulation) s.AddSingleton<SimulationViewModel>();
        s.AddSingleton<MainViewModel>();

        return s.BuildServiceProvider();
    }

    /// <summary>Starts a new instance (e.g. switching mode or applying a restore) and exits this one.</summary>
    public static void Restart(bool simulation)
    {
        var exe = Environment.ProcessPath!;
        var args = new List<string>();
        if (simulation) args.Add("--simulation");
        if (Environment.GetCommandLineArgs() is var cl && Array.FindIndex(cl, a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase)) is var i and >= 0 && i + 1 < cl.Length)
        {
            args.Add("--data-dir");
            args.Add($"\"{cl[i + 1]}\"");
        }
        var app = (App)Current;
        app._singleInstance?.ReleaseMutex();
        app._singleInstance?.Dispose();
        app._singleInstance = null;
        Process.Start(new ProcessStartInfo(exe, string.Join(" ", args)) { UseShellExecute = false });
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _retentionTimer?.Stop();
        if (_services is not null)
        {
            try
            {
                var pipeline = _services.GetRequiredService<InputPipeline>();
                Task.Run(() => pipeline.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(8));
                Task.Run(() => _services.GetRequiredService<CentralSyncService>().StopAsync()).Wait(TimeSpan.FromSeconds(5));
                Task.Run(() => _services.GetRequiredService<DbWriteQueue>().DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Shutdown error");
            }
            _services.Dispose();
        }
        Log.Information("Exited");
        Log.CloseAndFlush();
        try { _singleInstance?.ReleaseMutex(); } catch { /* not owned */ }
        base.OnExit(e);
    }
}
