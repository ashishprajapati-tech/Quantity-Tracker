using System.ComponentModel;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using QuantityTracker.Core.Input;

namespace QuantityTracker.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Warn before closing while entries are still being saved or could not be saved.
        var buffers = App.Services.GetRequiredService<IInputBufferManager>().GetAll();
        var saving = buffers.Count(b => b.IsSaving);
        var unsaved = buffers.Sum(b => b.UnsavedCount) + buffers.Count(b => b.HasUnsavedRetry);
        if (saving + unsaved > 0)
        {
            var msg = $"{saving} device(s) are still saving and {unsaved} entr{(unsaved == 1 ? "y has" : "ies have")} NOT been saved to the database.\n\n" +
                      "Closing now may lose them. Close anyway?";
            if (MessageBox.Show(this, msg, "Quantity Control Center", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }
}
