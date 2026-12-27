using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DropZone.Core;
using DropZone.Mtp;

namespace DropZone.App.Tests;

/// <summary>
/// Constructs the real window on an STA thread. XAML is parsed at construction time, so this
/// catches malformed markup, missing resource keys and mistyped event handler names — none of
/// which the compiler reports.
/// </summary>
[Collection("settings folder")]
public class PopupWindowSmokeTests
{
    internal static T OnStaThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60));

        if (failure is not null) throw new Exception($"STA thread threw: {failure}", failure);
        return result;
    }

    static Settings TempSettings(string root)
    {
        // TransferService writes the settings back on construction, so without this the run
        // would overwrite the real settings.json and point DropZone at this temp folder.
        Settings.ConfigDirectoryOverride = root;

        return new Settings
        {
            RootFolder = root,
            Alias = "smoke-test",
            ReceiveOnStart = false
        };
    }

    [Fact]
    public void Window_constructs_without_xaml_errors()
    {
        var root = Directory.CreateTempSubdirectory("dropzone-smoke-").FullName;

        try
        {
            var title = OnStaThread(() =>
            {
                var service = new TransferService(TempSettings(root));
                var window = new PopupWindow(service);
                var text = window.Title;
                window.Close();
                return text;
            });

            Assert.Equal("DropZone", title);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Lays one tab out without showing the window, so its row templates are really built.</summary>
    static FrameworkElement LayOut(PopupWindow window, int tab)
    {
        window.Tabs.SelectedIndex = tab;
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(430, 640));
        content.Arrange(new Rect(0, 0, 430, 640));
        content.UpdateLayout();
        return content;
    }

    static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var deeper in Find<T>(child)) yield return deeper;
        }
    }

    static T WithWindow<T>(Func<TransferService, PopupWindow, T> check, IPhoneSource? phone = null)
    {
        var root = Directory.CreateTempSubdirectory("dropzone-smoke-").FullName;

        try
        {
            return OnStaThread(() =>
            {
                var service = new TransferService(TempSettings(root), phone);
                var window = new PopupWindow(service);
                try { return check(service, window); }
                finally { window.Close(); }
            });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void A_rule_counts_once_the_popup_is_gone()
    {
        var folder = WithWindow((service, window) =>
        {
            (window.ShowActivated, window.Left, window.Top) = (false, -20000, -20000);
            window.Show();
            window.AddRuleButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            ((FilingRule)window.RuleList.Items[0]!).Folder = "Invoices";
            window.Hide();
            return service.Settings.FilingRules.Single().Folder;
        });

        Assert.Equal("Invoices", folder);
    }

    [Fact]
    public void A_run_is_listed_with_a_stop_button_until_it_has_ended()
    {
        var (before, after, detail) = WithWindow((service, window) =>
        {
            var run = service.Scripts.Run(service.Scripts.Create("wait.cmd", "@ping -n 30 127.0.0.1"));
            window.RefreshRuns();
            var stop = Find<Button>(LayOut(window, 3)).Single(b => b.Content is "Stop");
            var visible = stop.Visibility;

            run.Stop();
            run.Completion.Wait(TimeSpan.FromSeconds(10));
            window.RefreshRuns();
            LayOut(window, 3);
            return (visible, stop.Visibility, ((RunRow)stop.Tag).Detail);
        });

        Assert.Equal(Visibility.Visible, before);
        Assert.Equal(Visibility.Collapsed, after);
        Assert.StartsWith("stopped", detail);
    }

    [Fact]
    public void Only_the_rows_on_screen_ask_for_a_thumbnail()
    {
        var phone = new FakePhone();
        var (rows, all, limited, ticked) = WithWindow((service, window) =>
        {
            window.ShowMedia(Enumerable.Range(0, 500).Select(i =>
                new MtpItem($"p{i}", $"IMG_{i}.HEIC", 0, new DateTime(2025, 12 - i / 100, 1))));
            LayOut(window, 2);
            var built = Find<Image>((DependencyObject)window.Content).Count();
            for (var i = 0; i < 100 && phone.Asked.Count < built; i++) Thread.Sleep(20);
            Thread.Sleep(100);

            var before = window.PhotosTab.Header;
            window.FromMonthBox.SelectedItem = new MonthChoice(new DateTime(2025, 10, 1));
            window.ToMonthBox.SelectedItem = new MonthChoice(new DateTime(2025, 11, 1));
            window.SelectAllButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            return (built, before, window.PhotosTab.Header, window.ImportButton.Content);
        }, phone);

        Assert.InRange(rows, 3, 30);
        Assert.Equal(rows, phone.Asked.Count);
        Assert.Equal("Photos (500)", all);
        Assert.Equal("Photos (200)", limited);
        Assert.Equal("Import 200 selected", ticked);
    }

    [Fact]
    public async Task A_row_whose_thumbnail_was_given_up_loads_it_again()
    {
        var phone = new FakePhone
        {
            Picture = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7")
        };
        var loader = new ThumbnailLoader(phone, () => false);
        var rows = Enumerable.Range(0, ThumbnailLoader.MaxKept + 1)
            .Select(i => new MediaRow(new MtpItem($"p{i}", $"{i}.HEIC", 0, null), loader)).ToList();
        async Task Loads(MediaRow row)
        {
            var changed = new TaskCompletionSource();
            row.PropertyChanged += (_, _) => changed.TrySetResult();
            Assert.Null(row.Thumbnail);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(row.Thumbnail);
        }

        var gone = new TaskCompletionSource();
        await Loads(rows[0]);
        rows[0].PropertyChanged += (_, _) => gone.TrySetResult();
        foreach (var row in rows.Skip(1)) await Loads(row);
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(rows.Count, phone.Asked.Count);
        await Loads(rows[0]);
        Assert.Equal(rows.Count + 1, phone.Asked.Count);
    }

    [Fact]
    public void Service_creates_the_folder_layout()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dropzone-layout-{Guid.NewGuid():N}");

        try
        {
            var settings = TempSettings(root);
            _ = OnStaThread(() => new TransferService(settings));

            Assert.True(Directory.Exists(settings.ReceivedFolder));
            Assert.True(Directory.Exists(settings.SentFolder));
            Assert.True(Directory.Exists(settings.PhotoFolder));
            Assert.True(Directory.Exists(settings.ScriptsFolder));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
