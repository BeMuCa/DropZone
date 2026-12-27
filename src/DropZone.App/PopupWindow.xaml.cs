using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DropZone.Core;
using DropZone.LocalSend;
using DropZone.Mtp;
using Microsoft.Win32;

namespace DropZone.App;

public partial class PopupWindow : Window
{
    readonly TransferService _service;

    readonly ObservableCollection<PeerRow> _peers = [];
    readonly ObservableCollection<string> _outgoing = [];
    readonly List<string> _outgoingPaths = [];
    readonly ObservableCollection<HistoryRow> _sent = [];
    readonly ObservableCollection<HistoryRow> _received = [];
    readonly ObservableCollection<MediaRow> _photos = [];
    readonly ObservableCollection<MediaRow> _videos = [];
    readonly ListCollectionView _shownPhotos;
    readonly ListCollectionView _shownVideos;
    MediaFilter _months = new();
    readonly ObservableCollection<ScriptRow> _scripts = [];
    readonly ObservableCollection<RunRow> _runs = [];
    readonly ObservableCollection<InterpreterRow> _interpreters = [];
    readonly ObservableCollection<FilingRule> _rules = [];
    readonly DispatcherTimer _runTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    readonly System.Collections.Concurrent.ConcurrentQueue<MtpItem> _incoming = new();
    CancellationTokenSource? _phoneCts;
    DispatcherTimer? _flushTimer;
    IDisposable? _phoneLease;
    bool _suppressToggleEvents;

    public PopupWindow(TransferService service)
    {
        InitializeComponent();
        _service = service;

        RecipientBox.ItemsSource = _peers;
        OutgoingList.ItemsSource = _outgoing;
        SentList.ItemsSource = _sent;
        ReceivedList.ItemsSource = _received;
        PhotoList.ItemsSource = _shownPhotos = new ListCollectionView(_photos) { Filter = InMonths };
        VideoList.ItemsSource = _shownVideos = new ListCollectionView(_videos) { Filter = InMonths };
        RefreshMonths();
        ScriptList.ItemsSource = _scripts;
        RunList.ItemsSource = _runs;
        RuleList.ItemsSource = _rules;
        foreach (var rule in service.Settings.FilingRules) _rules.Add(rule.Copy());
        InterpreterList.ItemsSource = _interpreters;
        UpdateText.Text = $"Version {Updater.Current}";

        _service.AutoImport.Progress += stage => Dispatcher.BeginInvoke(() => ShowAutoImport(stage));
        _runTimer.Tick += (_, _) => RefreshRuns();
        _service.Scripts.RunsChanged += () => Dispatcher.BeginInvoke(RefreshRuns);
        _service.PeersChanged += () => Dispatcher.Invoke(RefreshPeers);
        _service.HistoryChanged += () => Dispatcher.Invoke(RefreshHistory);
        _service.ScriptInvoked += i => Dispatcher.Invoke(() =>
            StatusLine.Text = i.Allowed
                ? $"{i.Sender} started {i.ScriptName}"
                : $"{i.Sender} tried {i.ScriptName} — {i.Detail}");

        // Hiding does not take the focus out of a box, so the last edit would wait for the next visit.
        IsVisibleChanged += (_, _) => { if (!IsVisible) { SaveRules(); SaveHotkey(); } };
        Deactivated += (_, _) => { if (PinButton.IsChecked != true) Hide(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && PinButton.IsChecked != true) Hide(); };

        Drop += OnDrop;
        DragEnter += (_, e) => SetDropHighlight(e, true);
        DragOver += (_, e) => SetDropHighlight(e, true);
        DragLeave += (_, _) => SetDropHighlight(null, false);
    }

    // ---------- lifecycle ----------

    public void ShowInCorner()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 12;
        Top = area.Bottom - Height - 12;

        RefreshAll();
        Show();
        Activate();
        _ = _service.ScanAsync();
    }

    void RefreshAll()
    {
        RefreshSwitches();
        RefreshPeers();
        RefreshHistory();
        RefreshScripts();
        RefreshRuns();
        RefreshPhoneStatus();
        StatusLine.Text = (Application.Current as App)?.StartupMessage
                          ?? RuleProblem()
                          ?? DescribeNetwork();
    }

    string DescribeNetwork()
    {
        var addresses = _service.ListeningOn;
        return addresses.Count == 0
            ? "Not listening on any network — check your connection"
            : $"On {string.Join(", ", addresses)}";
    }

    void RefreshSwitches()
    {
        _suppressToggleEvents = true;
        ReceiveSwitch.IsChecked = _service.IsReceiving;
        RemoteScriptsSwitch.IsChecked = _service.Settings.AllowRemoteScripts;
        AutoPhotosSwitch.IsChecked = _service.Settings.AutoImportPhotos;
        AutoVideosSwitch.IsChecked = _service.Settings.AutoImportVideos;
        AutoAcceptSwitch.IsChecked = _service.Settings.AutoAccept;
        PinBox.Text = _service.Settings.Pin;
        ShortcutsSwitch.IsChecked = _service.ShortcutPort is not null;
        ShortcutTokenBox.Text = _service.Settings.ShortcutToken;
        ShortcutDetails.Visibility = _service.ShortcutPort is null ? Visibility.Collapsed : Visibility.Visible;
        ShortcutAddressBox.Text = string.Join("\n",
            PeerDiscovery.UsableInterfaceAddresses().Select(a => $"http://{a}:{_service.ShortcutPort}"));
        HotkeyBox.Text = _service.Settings.ClipboardHotkey;
        TextToClipboardSwitch.IsChecked = _service.Settings.ReceivedTextToClipboard;
        _suppressToggleEvents = false;

        ReceivingHint.Text = _service.IsReceiving
            ? $"Visible as \"{_service.Settings.Alias}\" on this network"
            : _service.ShortcutPort is null
                ? "Other devices cannot send to this PC"
                : "Only iPhone shortcuts can send to this PC";
    }

    // ---------- peers ----------

    void RefreshPeers()
    {
        var selected = (RecipientBox.SelectedItem as PeerRow)?.Peer.Fingerprint;

        _peers.Clear();
        foreach (var p in _service.Peers) _peers.Add(new PeerRow(p));

        RecipientBox.SelectedItem = _peers.FirstOrDefault(r => r.Peer.Fingerprint == selected) ?? _peers.FirstOrDefault();
    }

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ScanButton.IsEnabled = false;
        StatusLine.Text = "Scanning the network…";
        try
        {
            await _service.ScanAsync(thorough: true);
            StatusLine.Text = $"{_service.Peers.Count} device(s) found";
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }
        finally
        {
            ScanButton.IsEnabled = true;
        }
    }

    async void AddPeer_Click(object sender, RoutedEventArgs e)
    {
        var text = await AskWindow.ShowAsync("IP address of the device:", "Add", withInput: true);
        if (string.IsNullOrWhiteSpace(text)) return;

        if (!PeerProbe.TryParseAddress(text, out var address))
        {
            StatusLine.Text = $"\"{text}\" is not an IPv4 address";
            return;
        }

        var peer = await _service.AddPeerAsync(address);
        StatusLine.Text = peer is null ? $"No other LocalSend device answers at {address}" : $"Added {peer.Alias}";
    }

    // ---------- history ----------

    void RefreshHistory()
    {
        _sent.Clear();
        foreach (var e in _service.History.By(TransferDirection.Sent)) _sent.Add(new HistoryRow(e));

        _received.Clear();
        foreach (var e in _service.History.By(TransferDirection.Received)) _received.Add(new HistoryRow(e));

        NoSentText.Visibility = _sent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoReceivedText.Visibility = _received.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void HistoryRow_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HistoryRow row) return;

        var entry = row.Entry;

        if (entry.Text is { } text)
        {
            Clipboard.SetDataObject(text);
            StatusLine.Text = "Message copied";
            return;
        }

        var target = entry.Folder is not null && Directory.Exists(entry.Folder)
            ? entry.Folder
            : entry.Files.Select(f => f.Path).FirstOrDefault(File.Exists);

        if (target is null)
        {
            StatusLine.Text = "Those files are no longer on disk";
            return;
        }

        Reveal(target);
    }

    static void Reveal(string path)
    {
        var arguments = Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
    }

    // ---------- sending ----------

    void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Choose files to send" };
        if (dialog.ShowDialog(this) != true) return;

        AddOutgoing(dialog.FileNames);
    }

    void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "Choose folders to send" };
        if (dialog.ShowDialog(this) != true) return;

        AddOutgoing(dialog.FolderNames);
    }

    void AddOutgoing(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(Path.Exists))
        {
            if (_outgoingPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            _outgoingPaths.Add(path);
            _outgoing.Add(Directory.Exists(path)
                ? $"📁 {Path.GetFileName(Path.TrimEndingDirectorySeparator(path))}"
                : Path.GetFileName(path));
        }

        DropText.Text = _outgoingPaths.Count == 0
            ? "Drop files here, or use Add files"
            : $"{_outgoingPaths.Count} item(s) ready";
    }

    void ClearFiles_Click(object sender, RoutedEventArgs e)
    {
        _outgoingPaths.Clear();
        _outgoing.Clear();
        DropText.Text = "Drop files here, or use Add files";
    }

    void SetDropHighlight(DragEventArgs? e, bool active)
    {
        if (e is not null)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        DropArea.BorderBrush = new SolidColorBrush(active
            ? Color.FromRgb(0x58, 0xA6, 0xFF)
            : Color.FromRgb(0x4A, 0x4E, 0x54));
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        SetDropHighlight(null, false);

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;

        Tabs.SelectedIndex = 0;
        AddOutgoing(paths);
    }

    CancellationTokenSource? _sendCts;

    /// <summary>Runs a send, asking for the PIN when the other device wants one.</summary>
    internal static async Task WithPinAsync(Func<string?, Task> send)
    {
        string? pin = null;
        while (true)
        {
            try
            {
                await send(pin);
                return;
            }
            catch (PinRequiredException ex)
            {
                pin = await AskWindow.ShowAsync($"{ex.Message}\n\nPIN shown on the other device:", "Send", withInput: true);
                if (string.IsNullOrEmpty(pin)) throw;
            }
        }
    }

    async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_sendCts is not null)
        {
            _sendCts.Cancel();
            return;
        }

        if (RecipientBox.SelectedItem is not PeerRow target)
        {
            StatusLine.Text = "Pick a device first — press Scan if the list is empty";
            return;
        }

        if (_outgoingPaths.Count == 0)
        {
            StatusLine.Text = "Add files first";
            return;
        }

        using var cts = _sendCts = new CancellationTokenSource();
        SendButton.Content = "Cancel";
        SendProgressBar.Value = 0;
        SendProgressBar.Visibility = Visibility.Visible;
        try
        {
            var paths = _outgoingPaths.ToList();
            var progress = new Progress<SendProgress>(p =>
            {
                if (_sendCts != cts) return; // a late report must not overwrite the result
                SendProgressBar.Value = p.Fraction * 100;
                StatusLine.Text = $"Sending {p.FileName} ({p.FileIndex}/{p.FileCount}) — " +
                                  $"{Human.Bytes(p.BytesSent)} of {Human.Bytes(p.BytesTotal)}";
            });

            await WithPinAsync(pin => _service.SendAsync(target.Peer, paths, progress, cts.Token, pin));

            _sendCts = null;
            _service.RememberRecipient(target.Peer);
            StatusLine.Text = $"Sent {paths.Count} item(s) to {target.Peer.Alias}";
            ClearFiles_Click(sender, e);
        }
        catch (OperationCanceledException)
        {
            StatusLine.Text = "Sending cancelled";
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }
        finally
        {
            _sendCts = null;
            SendButton.Content = "Send";
            SendProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    async void SendText_Click(object sender, RoutedEventArgs e)
    {
        if (RecipientBox.SelectedItem is not PeerRow target)
        {
            StatusLine.Text = "Pick a device first";
            return;
        }

        var text = MessageBox_Text();
        if (string.IsNullOrWhiteSpace(text)) return;

        SendTextButton.IsEnabled = false;
        try
        {
            await WithPinAsync(pin => _service.SendTextAsync(target.Peer, text, pin: pin));
            _service.RememberRecipient(target.Peer);
            StatusLine.Text = $"Message sent to {target.Peer.Alias}";
            MessageBox.Clear();
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }
        finally
        {
            SendTextButton.IsEnabled = true;
        }
    }

    string MessageBox_Text() => MessageBox.Text;

    // ---------- receiving ----------

    void ReceiveSwitch_Changed(object sender, RoutedEventArgs e) => ApplyReceiveToggle(ReceiveSwitch.IsChecked == true);

    void AutoAccept_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;

        _service.Settings.AutoAccept = AutoAcceptSwitch.IsChecked == true;
        _service.Settings.Save();
    }

    void Pin_Changed(object sender, RoutedEventArgs e)
    {
        _service.Settings.Pin = PinBox.Text.Trim();
        _service.Settings.Save();
    }

    void AddRule_Click(object sender, RoutedEventArgs e) => _rules.Add(new FilingRule());

    void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FilingRule rule) return;

        _rules.Remove(rule);
        SaveRules();
    }

    void RuleUp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FilingRule rule || _rules.IndexOf(rule) is not (> 0 and var index)) return;

        _rules.Move(index, index - 1);
        SaveRules();
    }

    void Rule_LostFocus(object sender, RoutedEventArgs e) => SaveRules();

    void SaveRules()
    {
        if (RuleProblem() is { } problem) StatusLine.Text = problem;
        if (JsonSerializer.Serialize<IEnumerable<FilingRule>>(_rules) ==
            JsonSerializer.Serialize<IEnumerable<FilingRule>>(_service.Settings.FilingRules)) return;

        _service.Settings.FilingRules = _rules.Select(r => r.Copy()).ToList();
        _service.Settings.Save();
    }

    string? RuleProblem() =>
        _rules.FirstOrDefault(r => r.Folder.Trim().Length > 0 &&
                                   !SafeFolder.TryResolve(_service.Settings.ReceivedFolder, r.Folder.Trim(), out _)) is { } wrong
            ? $"\"{wrong.Folder}\" cannot be used as a folder name"
            : null;

    async void ApplyReceiveToggle(bool wanted)
    {
        if (_suppressToggleEvents) return;

        try
        {
            await _service.SetReceivingAsync(wanted);
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }

        RefreshSwitches();
        App.Current.Dispatcher.Invoke(() => (Application.Current as App)?.SyncTrayIcon());
    }

    // ---------- phone ----------

    void AutoImport_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;

        _service.Settings.AutoImportPhotos = AutoPhotosSwitch.IsChecked == true;
        _service.Settings.AutoImportVideos = AutoVideosSwitch.IsChecked == true;
        _service.Settings.Save();
    }

    void ShowAutoImport(string? stage)
    {
        // Late news of an automatic import must not cover a scan started since.
        if (_phoneLease is not null) return;

        PhoneScanButton.Content = stage is null ? "Scan" : "Stop";
        if (stage is null) RefreshPhoneStatus();
        else
        {
            PhoneScanButton.IsEnabled = true;
            PhoneStatusText.Text = stage;
        }
    }

    async void RefreshPhoneStatus()
    {
        // The phone tolerates one conversation at a time, and a status check disconnects when
        // it finishes — which would pull the rug out from under a running scan or import.
        if (_service.Phone.IsBusy) return;

        PhoneStatusText.Text = "Checking…";
        var status = await Task.Run(_service.PhoneStatus);

        if (_service.Phone.IsBusy) return;

        PhoneStatusText.Text = status.Describe();
        PhoneScanButton.IsEnabled = status is { Connected: true, Unlocked: true };
    }

    /// <summary>
    /// Rows arrive from a background thread thousands at a time; marshalling each one
    /// individually would spend the whole scan in the dispatcher queue, so they are buffered
    /// and flushed a few times a second.
    /// </summary>
    void StartMediaFlushTimer()
    {
        _flushTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };

        _flushTimer.Tick -= FlushMediaBuffer;
        _flushTimer.Tick += FlushMediaBuffer;
        _flushTimer.Start();
    }

    void FlushMediaBuffer(object? sender, EventArgs e)
    {
        var flushed = 0;
        while (flushed < 500 && _incoming.TryDequeue(out var item))
        {
            var row = new MediaRow(item, _service.Thumbnails);
            if (MediaClassifier.Classify(item.Name) == MediaKind.Video) _videos.Add(row);
            else _photos.Add(row);
            flushed++;
        }

        if (flushed == 0) return;

        ShowCounts();
        ImportButton.IsEnabled = _photos.Count + _videos.Count > 0;
    }

    /// <summary>Fills the list in one go, as a finished scan leaves it.</summary>
    internal void ShowMedia(IEnumerable<MtpItem> items)
    {
        foreach (var item in items) _incoming.Enqueue(item);
        FinishMedia();
    }

    void FinishMedia()
    {
        while (!_incoming.IsEmpty) FlushMediaBuffer(null, EventArgs.Empty);
        _flushTimer?.Stop();
        RefreshMonths();
    }

    async void PhoneScan_Click(object sender, RoutedEventArgs e)
    {
        if (_phoneLease is not null)
        {
            _phoneCts?.Cancel();
            return;
        }

        if (_service.AutoImport.IsImporting)
        {
            _service.AutoImport.Cancel();
            return;
        }

        if ((_phoneLease = _service.Phone.TryEnter()) is null)
        {
            PhoneStatusText.Text = "The phone is busy";
            return;
        }

        _phoneCts = new CancellationTokenSource();

        PhoneScanButton.Content = "Stop";
        PhoneProgress.Visibility = Visibility.Visible;
        PhoneProgress.IsIndeterminate = false;
        PhoneProgress.Value = 0;

        _service.Thumbnails.Clear();
        _photos.Clear();
        _videos.Clear();
        ShowCounts();
        _incoming.Clear();
        StartMediaFlushTimer();

        try
        {
            await _service.ScanPhoneAsync(
                _incoming.Enqueue,
                new Progress<ScanProgress>(p =>
                {
                    PhoneStatusText.Text = p.FoldersTotal == 0
                        ? p.Stage
                        : $"{p.Stage} — {p.FilesFound} found ({p.FoldersDone}/{p.FoldersTotal})";
                    PhoneProgress.Value = p.Fraction * 100;
                }),
                _phoneCts.Token);

            PhoneStatusText.Text = $"{_photos.Count + _incoming.Count} files found";
        }
        catch (OperationCanceledException)
        {
            PhoneStatusText.Text = "Scan stopped";
        }
        catch (Exception ex)
        {
            PhoneStatusText.Text = ex.Message;
        }
        finally
        {
            ReleasePhone();
            FinishMedia();

            PhoneProgress.Visibility = Visibility.Collapsed;
            PhoneScanButton.Content = "Scan";
            PhoneScanButton.IsEnabled = true;
            PhoneStatusText.Text = $"{_photos.Count} photos, {_videos.Count} videos";
        }
    }

    IEnumerable<MediaRow> AllMedia() => _photos.Concat(_videos);

    void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in ShownMedia()) row.Selected = true;
        ShowCounts();
    }

    void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in AllMedia()) row.Selected = false;
        ShowCounts();
    }

    void MediaTick_Click(object sender, RoutedEventArgs e) => ShowCounts();

    IEnumerable<MediaRow> ShownMedia() => _shownPhotos.Cast<MediaRow>().Concat(_shownVideos.Cast<MediaRow>());

    bool InMonths(object row) => _months.Matches(((MediaRow)row).Item);

    void ShowCounts()
    {
        PhotosTab.Header = $"Photos ({_shownPhotos.Count})";
        VideosTab.Header = $"Videos ({_shownVideos.Count})";

        // Ticks outside the shown months still count, so say how many there are.
        var ticked = AllMedia().Count(r => r.Selected);
        ImportButton.Content = ticked == 0 ? "Import selected" : $"Import {ticked} selected";
    }

    /// <summary>Offers the months the list holds and keeps the chosen ones where they still exist.</summary>
    void RefreshMonths()
    {
        var choices = MonthChoice.For(AllMedia());

        foreach (var box in new[] { FromMonthBox, ToMonthBox })
        {
            var chosen = box.SelectedItem as MonthChoice;
            box.ItemsSource = choices;
            box.SelectedItem = chosen is not null && choices.Contains(chosen) ? chosen : choices[0];
        }
    }

    void Month_Changed(object sender, SelectionChangedEventArgs e)
    {
        _months = new MediaFilter(
            FromMonth: (FromMonthBox.SelectedItem as MonthChoice)?.Month,
            ToMonth: (ToMonthBox.SelectedItem as MonthChoice)?.Month);

        _shownPhotos.Refresh();
        _shownVideos.Refresh();
        ShowCounts();
    }

    void ReleasePhone()
    {
        _phoneLease?.Dispose();
        _phoneLease = null;
    }

    void OpenPhotos_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_service.Settings.PhotoFolder);
        Reveal(_service.Settings.PhotoFolder);
    }

    async void Import_Click(object sender, RoutedEventArgs e)
    {
        var chosen = AllMedia().Where(r => r.Selected).Select(r => r.Item).ToList();
        if (chosen.Count == 0)
        {
            PhoneStatusText.Text = "Tick some files first, or press All";
            return;
        }

        if (_phoneLease is not null || (_phoneLease = _service.Phone.TryEnter()) is null)
        {
            PhoneStatusText.Text = "Wait until the phone is free, or press Stop";
            return;
        }

        _phoneCts = new CancellationTokenSource();

        ImportButton.IsEnabled = false;
        PhoneScanButton.IsEnabled = false;
        PhoneProgress.Visibility = Visibility.Visible;
        PhoneProgress.IsIndeterminate = false;

        try
        {
            var result = await _service.ImportPhoneAsync(
                chosen,
                new Progress<ImportProgress>(p =>
                {
                    PhoneStatusText.Text = p.Stage;
                    PhoneProgress.Value = p.Fraction * 100;
                }),
                _phoneCts.Token);

            PhoneStatusText.Text = result.Failed == 0
                ? $"Imported {result.Copied}, skipped {result.Skipped}"
                : $"Imported {result.Copied}, skipped {result.Skipped}, failed {result.Failed}";
        }
        catch (OperationCanceledException)
        {
            PhoneStatusText.Text = "Import cancelled";
        }
        catch (Exception ex)
        {
            PhoneStatusText.Text = ex.Message;
        }
        finally
        {
            ReleasePhone();
            PhoneProgress.Visibility = Visibility.Collapsed;
            ImportButton.IsEnabled = true;
            PhoneScanButton.IsEnabled = true;
        }
    }

    // ---------- scripts ----------

    void RefreshScripts()
    {
        _scripts.Clear();
        foreach (var s in _service.Scripts.All()) _scripts.Add(new ScriptRow(s, _service.Scripts));
        NoScriptsText.Visibility = _scripts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        PairedList.ItemsSource = _service.Settings.PairedDevices.ToList();

        if (_interpreters.Count == 0)
        {
            foreach (var (extension, command) in _service.Settings.Interpreters.OrderBy(p => p.Key))
                _interpreters.Add(new InterpreterRow(extension, command, OnInterpreterChanged));
        }
    }

    /// <summary>Rows are kept rather than rebuilt, so an opened output stays open while it grows.</summary>
    internal void RefreshRuns()
    {
        var runs = _service.Scripts.RecentRuns;

        foreach (var gone in _runs.Where(row => !runs.Contains(row.Run)).ToList()) _runs.Remove(gone);
        for (var i = 0; i < runs.Count; i++)
            if (i >= _runs.Count || _runs[i].Run != runs[i]) _runs.Insert(i, new RunRow(runs[i]));

        foreach (var row in _runs.Where(row => row.ShownRunning)) row.Refresh();

        NoRunsText.Visibility = _runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _runTimer.IsEnabled = IsVisible && _runs.Any(row => row.IsRunning);
    }

    async void StopRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RunRow row) return;

        // Ending a whole process tree takes long enough to be felt.
        await Task.Run(row.Run.Stop);
        await Task.WhenAny(row.Run.Completion, Task.Delay(2000));
        StatusLine.Text = $"{row.Title}: {row.Run.Status}";
    }

    void Unpair_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;

        _service.Settings.PairedDevices.Remove(device);
        _service.Settings.Save();
        RefreshScripts();
    }

    void OnInterpreterChanged(string extension, string command)
    {
        _service.Settings.Interpreters[extension] = command;
        _service.Settings.Save();

        // The registry shares this dictionary instance, so rebuilding the rows is enough to
        // show the new command line.
        RefreshScripts();
        StatusLine.Text = $"{extension} now runs with: {command}";
    }

    void ReloadScripts_Click(object sender, RoutedEventArgs e)
    {
        _service.Scripts.Reload();
        RefreshScripts();
    }

    void OpenScripts_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_service.Settings.ScriptsFolder);
        Reveal(_service.Settings.ScriptsFolder);
    }

    void RunScript_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ScriptRow row) return;

        var arguments = string.IsNullOrWhiteSpace(row.Arguments) ? null : row.Arguments.Trim();

        try
        {
            _service.Scripts.Run(row.Info, arguments);
            StatusLine.Text = arguments is null
                ? $"Started {row.Info.DisplayName}"
                : $"Started {row.Info.DisplayName} {arguments}";
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }
    }

    void EditScript_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ScriptInfo info) return;

        try
        {
            ScriptRegistry.OpenForEditing(info);
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }
    }

    void RemoteScript_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: ScriptInfo info } box) return;

        _service.Scripts.SetRemoteEnabled(info.Name, box.IsChecked == true);

        if (box.IsChecked == true && !_service.Settings.AllowRemoteScripts)
            StatusLine.Text = "Also switch on Remote start above";
    }

    void RemoteScripts_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;

        _service.Settings.AllowRemoteScripts = RemoteScriptsSwitch.IsChecked == true;
        _service.Settings.Save();
    }

    // ---------- more ----------

    async void Shortcuts_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;

        try
        {
            await _service.SetShortcutsAsync(ShortcutsSwitch.IsChecked == true);
            _service.Settings.ShortcutsEnabled = _service.ShortcutPort is not null;
            _service.Settings.Save();
        }
        catch (Exception ex)
        {
            StatusLine.Text = ex.Message;
        }

        RefreshSwitches();
    }

    void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetDataObject(_service.Settings.ShortcutToken);
            StatusLine.Text = "Token copied";
        }
        catch (ExternalException)
        {
            StatusLine.Text = "Another program is using the clipboard. Try again.";
        }
    }

    void RenewToken_Click(object sender, RoutedEventArgs e)
    {
        _service.Settings.RenewShortcutToken();
        _service.Settings.Save();
        RefreshSwitches();
        StatusLine.Text = "New token. Shortcuts with the old one no longer work.";
    }

    static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromMinutes(10) };
    readonly Updater _updater = new(UpdateHttp);
    Release? _release;

    /// <summary>The first click looks for a release, the second installs it.</summary>
    async void Update_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        try
        {
            if (_release is null)
            {
                UpdateText.Text = "Asking GitHub…";
                _release = await _updater.FindNewerAsync(Updater.Current);
                if (_release is null)
                {
                    UpdateText.Text = $"Version {Updater.Current} is up to date";
                    return;
                }

                UpdateText.Text = $"Version {_release.Version} is available, this is {Updater.Current}. DropZone restarts to install it.";
                UpdateButton.Content = "Install";
                return;
            }

            if (_sendCts is not null || _service.Phone.IsBusy)
            {
                UpdateText.Text = "A transfer is running. Install the update when it has finished.";
                return;
            }

            UpdateText.Text = $"Downloading version {_release.Version}…";
            Updater.StartInstaller(await _updater.DownloadAsync(_release));
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateText.Text = $"The update failed: {ex.Message}";
        }
        finally
        {
            UpdateButton.IsEnabled = true;
        }
    }

    void Hotkey_LostFocus(object sender, RoutedEventArgs e) => SaveHotkey();

    void Hotkey_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveHotkey();
    }

    void SaveHotkey()
    {
        var wanted = HotkeyBox.Text.Trim();
        if (wanted == _service.Settings.ClipboardHotkey) return;

        if ((Application.Current as App)?.SetClipboardHotkey(wanted) is { } problem)
        {
            StatusLine.Text = problem;
            HotkeyBox.Text = _service.Settings.ClipboardHotkey;
            return;
        }

        _service.Settings.ClipboardHotkey = wanted;
        _service.Settings.Save();
        StatusLine.Text = wanted.Length == 0 ? "Hotkey off" : $"{wanted} sends the clipboard";
    }

    void TextToClipboard_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;

        _service.Settings.ReceivedTextToClipboard = TextToClipboardSwitch.IsChecked == true;
        _service.Settings.Save();
    }

    // ---------- chrome ----------

    void OpenRoot_Click(object sender, RoutedEventArgs e)
    {
        _service.Settings.EnsureFolders();
        Reveal(_service.Settings.RootFolder);
    }

    void Close_Click(object sender, RoutedEventArgs e) => Hide();
}
