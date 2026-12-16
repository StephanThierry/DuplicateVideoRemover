using Avalonia.Controls;

namespace DuplicateVideoRemover.Desktop.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string text)
    {
        StatusText.Text = text;
    }

    public void SetIndeterminate(bool indeterminate)
    {
        LoadProgress.IsIndeterminate = indeterminate;
    }

    public void SetProgress(double percent)
    {
        LoadProgress.IsIndeterminate = false;
        LoadProgress.Value = percent;
    }
}
