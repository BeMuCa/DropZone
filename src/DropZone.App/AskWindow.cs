using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DropZone.App;

/// <summary>One question on top of everything else, with an optional text field.</summary>
sealed class AskWindow : Window
{
    readonly TextBox? _input;
    string? _answer;

    AskWindow(string question, string confirm, bool withInput)
    {
        Title = "DropZone";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1F, 0x22));

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = question,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5)),
            Margin = new Thickness(0, 0, 0, 14)
        });

        if (withInput)
        {
            _input = new TextBox { Margin = new Thickness(0, 0, 0, 14), Padding = new Thickness(5) };
            panel.Children.Add(_input);
            Loaded += (_, _) => _input.Focus();
        }

        var yes = new Button { Content = confirm, IsDefault = withInput, Padding = new Thickness(14, 5, 14, 5) };
        yes.Click += (_, _) => { _answer = _input?.Text ?? ""; Close(); };

        var no = new Button
        {
            Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0)
        };
        no.Click += (_, _) => Close();

        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { yes, no }
        });

        Content = panel;
    }

    /// <summary>Must be called on the UI thread. Null when cancelled, or when the token fires first.</summary>
    public static async Task<string?> ShowAsync(
        string question, string confirm, bool withInput = false, CancellationToken cancellationToken = default)
    {
        var window = new AskWindow(question, confirm, withInput);
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        window.Activate();

        using var registration = cancellationToken.Register(() => window.Dispatcher.BeginInvoke(window.Close));
        await closed.Task;

        return window._answer;
    }
}
