using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.Views;

public partial class PopupWindow : Window
{
    public PopupWindow() : this(string.Empty)
    {
    }

    public PopupWindow(string error)
    {
        InitializeComponent();
        ErrorTextBlock.Text = error;
    }

    public void FlashTaskbar()
    {
        // On X11 the window manager must have mapped the window before it honours the request
        Dispatcher.UIThread.Post(() => WindowAttention.Request(this), DispatcherPriority.Background);
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        this.Close();
    }
}
