using System.Diagnostics;
using QuantityTracker.CentralClient;

namespace QuantityTracker.Desktop.Services;

/// <summary>Opens Google's sign-in page in the admin's default browser (never an embedded browser: Google refuses those).</summary>
public sealed class SystemBrowser : IBrowserLauncher
{
    public Task OpenAsync(Uri url, CancellationToken ct)
    {
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
