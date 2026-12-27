using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DropZone.Core;

namespace DropZone.App.Tests;

[Collection("settings folder")]
public sealed class ShortcutServerTests : IAsyncLifetime
{
    readonly string _root = Directory.CreateTempSubdirectory("dropzone-shortcuts-").FullName;
    readonly Clock _clock = new();
    readonly HttpClient _phone = new();
    Settings _settings = null!;
    TransferHistory _history = null!;
    ScriptRegistry _scripts = null!;
    ShortcutServer _server = null!;

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async Task InitializeAsync()
    {
        Settings.ConfigDirectoryOverride = _root;
        _settings = new Settings { RootFolder = _root, Alias = "shortcut-test", ReceiveOnStart = false, AllowRemoteScripts = true, ShortcutPort = 0 };
        _settings.EnsureFolders();
        _settings.RenewShortcutToken();
        _history = new TransferHistory(_settings.HistoryPath);
        _scripts = new ScriptRegistry(_settings.ScriptsFolder, _settings.ScriptConfigPath);
        _server = new ShortcutServer(_settings, new ReceivedFiler(_settings, _history), _scripts, _clock) { RunWaitSeconds = 2 };
        await _server.StartAsync(0);
        _phone.BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}");
        Use(_settings.ShortcutToken);
    }

    public async Task DisposeAsync()
    {
        _phone.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Use(string? token) =>
        _phone.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);

    /// <summary>The folder comes last, as a shortcut may send it.</summary>
    static MultipartFormDataContent Form(string? folder, params (string Name, string Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, content) in files) form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", name);
        if (folder is not null) form.Add(new StringContent(folder), "folder");
        return form;
    }

    static async Task<(HttpStatusCode Status, JsonElement Body)> Read(HttpResponseMessage response) =>
        (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());

    async Task<(HttpStatusCode Status, JsonElement Body)> Upload(string? folder, params (string, string)[] files) =>
        await Read(await _phone.PostAsync("/upload", Form(folder, files)));

    async Task<(HttpStatusCode Status, JsonElement Body)> Run(string command) =>
        await Read(await _phone.PostAsJsonAsync("/run", new { command }));

    static string Message(JsonElement body) => body.GetProperty("message").GetString()!;

    string InReceived(params string[] parts) => Path.Combine([_settings.ReceivedFolder, .. parts]);

    string[] AllReceived() => Directory.GetFileSystemEntries(_settings.ReceivedFolder, "*", SearchOption.AllDirectories);

    [Fact]
    public async Task Files_go_to_the_folder_that_was_asked_for_and_into_the_history()
    {
        var (status, body) = await Upload("Verträge/2026", ("Müller.pdf", "one"), ("b.pdf", "two"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2 file(s) saved in Verträge/2026", Message(body));
        Assert.Equal("Verträge/2026/Müller.pdf", body.GetProperty("files")[0].GetString());
        Assert.Equal("one", File.ReadAllText(InReceived("Verträge", "2026", "Müller.pdf")));
        Assert.Equal(["Verträge"], Directory.GetDirectories(_settings.ReceivedFolder).Select(Path.GetFileName)); // no empty dated folder

        var entry = Assert.Single(_history.Entries);
        Assert.Equal((TransferDirection.Received, "Shortcut", 2), (entry.Direction, entry.PeerAlias, entry.Files.Count));
        Assert.Equal(InReceived("Verträge", "2026"), entry.Folder);
    }

    [Fact]
    public async Task Without_a_folder_the_rules_decide()
    {
        _settings.FilingRules = [new FilingRule { Extension = "pdf", Sender = "Shortcut", Folder = "Papers" }];

        await Upload(null, ("a.pdf", "x"));
        var (_, body) = await Upload("", ("a.txt", "x"));

        Assert.True(File.Exists(InReceived("Papers", "a.pdf")));
        Assert.Matches(@"^1 file\(s\) saved in \d{4}-\d\d-\d\d \d\d-\d\d-\d\d Shortcut", Message(body));
    }

    [Fact]
    public async Task Nothing_is_overwritten_not_even_by_requests_at_the_same_time()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Upload("Scans", ("scan.pdf", $"{i}"), ("scan.pdf", $"again {i}"))));

        var contents = Directory.GetFiles(InReceived("Scans")).Select(File.ReadAllText).ToList();
        Assert.Equal(16, contents.Distinct().Count());
        Assert.Equal(8, _history.Entries.Count);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData(@"C:\outside")]
    [InlineData("/outside")]
    [InlineData("Invoices/../../outside")]
    [InlineData("NUL")]
    public async Task A_folder_that_leads_out_of_Received_is_refused_and_nothing_stays(string folder)
    {
        var (status, _) = await Upload(folder, ("a.pdf", "x"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(AllReceived());
        Assert.Empty(_history.Entries);
    }

    [Theory]
    [InlineData("../../evil.txt")]
    [InlineData(@"C:\Windows\evil.txt")]
    public async Task A_file_name_cannot_lead_anywhere_either(string name)
    {
        await Upload("In", (name, "x"));

        Assert.Equal([InReceived("In", "evil.txt")], AllReceived().Where(File.Exists));
    }

    [Fact]
    public async Task A_file_that_cannot_be_moved_is_kept_and_the_answer_says_where()
    {
        File.WriteAllText(InReceived("Taken"), "a file, not a folder");

        var (status, body) = await Upload("Taken", ("a.pdf", "x"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.EndsWith("because Taken could not be used", Message(body));
        Assert.Equal("x", File.ReadAllText(InReceived(body.GetProperty("files")[0].GetString()!)));
    }

    [Fact]
    public async Task An_upload_that_breaks_off_leaves_nothing_behind()
    {
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(IPAddress.Loopback, _server.Port);
            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST /upload HTTP/1.1\r\nHost: pc\r\nAuthorization: Bearer {_settings.ShortcutToken}\r\n" +
                "Content-Type: multipart/form-data; boundary=b\r\nContent-Length: 1000000\r\n\r\n" +
                "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"done.txt\"\r\n\r\nwhole\r\n" +
                "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"half.txt\"\r\n\r\n" + new string('x', 200_000)));
            for (var i = 0; i < 100 && !AllReceived().Any(p => p.EndsWith("half.txt")); i++) await Task.Delay(50);
            Assert.Contains(AllReceived(), p => p.EndsWith("half.txt"));
        }

        for (var i = 0; i < 100 && AllReceived().Length > 0; i++) await Task.Delay(50);
        Assert.Empty(AllReceived());
        Assert.Empty(_history.Entries);
    }

    [Fact]
    public async Task Only_uploads_may_be_large()
    {
        var large = new string('x', 300_000);

        Assert.Equal(HttpStatusCode.OK, (await Upload("Big", ("big.txt", large))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Run(large)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(large, ("a.txt", "x"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload("NoFile")).Status);
    }

    [Fact]
    public async Task The_list_has_the_named_folders_only()
    {
        foreach (var name in new[] { "Invoices/2026", "Contracts", "2026-01-01 12-00-00 phone/Album" })
            Directory.CreateDirectory(InReceived(name));

        var (_, body) = await Read(await _phone.GetAsync("/folders"));

        Assert.Equal(["Contracts", "Invoices", "Invoices/2026"], body.GetProperty("folders").EnumerateArray().Select(f => f.GetString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    [InlineData("")]
    public async Task Nothing_works_without_the_token(string? token)
    {
        _scripts.Create("mark.cmd", "@echo x > ran.txt");
        _scripts.SetRemoteEnabled("mark.cmd", true);
        Use(token);
        if (token == "") _settings.ShortcutToken = ""; // an empty one must not match an empty one

        Assert.Equal(HttpStatusCode.Unauthorized, (await Upload("In", ("a.pdf", "x"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Run("mark")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _phone.GetAsync("/folders")).StatusCode);
        Assert.Empty(AllReceived());
        Assert.Empty(_scripts.RecentRuns);
    }

    [Fact]
    public async Task A_renewed_token_counts_at_once()
    {
        _settings.RenewShortcutToken();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _phone.GetAsync("/folders")).StatusCode);

        Use(_settings.ShortcutToken);
        Assert.Equal(HttpStatusCode.OK, (await _phone.GetAsync("/folders")).StatusCode);
    }

    [Fact]
    public async Task After_five_wrong_tokens_even_the_right_one_has_to_wait()
    {
        Use("wrong");
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _phone.GetAsync("/folders")).StatusCode);

        Use(_settings.ShortcutToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _phone.GetAsync("/folders")).StatusCode);

        _clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(HttpStatusCode.OK, (await _phone.GetAsync("/folders")).StatusCode);
    }

    [Fact]
    public async Task A_web_page_is_refused_even_with_the_token()
    {
        _phone.DefaultRequestHeaders.Add("Origin", "http://example.com");

        Assert.Equal(HttpStatusCode.Forbidden, (await _phone.GetAsync("/folders")).StatusCode);
    }

    [Fact]
    public async Task A_script_returns_its_exit_code_and_output()
    {
        _scripts.Create("hello.cmd", "@echo hello %1\r\n@exit /b 3");
        _scripts.SetRemoteEnabled("hello.cmd", true);

        var (status, body) = await Run("hello you");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("failed, exit code 3", body.GetProperty("status").GetString());
        Assert.Equal(3, body.GetProperty("exitCode").GetInt32());
        Assert.Equal("hello you\n", body.GetProperty("output").GetString());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_script_needs_remote_start_and_its_own_tick(bool remoteStart, bool ticked)
    {
        _settings.AllowRemoteScripts = remoteStart;
        _scripts.Create("hello.cmd", "@echo hello");
        _scripts.SetRemoteEnabled("hello.cmd", ticked);

        Assert.Equal(HttpStatusCode.Forbidden, (await Run("hello")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Run("nosuch")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Run("help")).Status);
        Assert.Empty(_scripts.RecentRuns);
    }

    [Fact]
    public async Task A_long_script_is_answered_while_it_still_runs()
    {
        _scripts.Create("long.cmd", "@echo begun\r\n@ping -n 30 127.0.0.1 >nul");
        _scripts.SetRemoteEnabled("long.cmd", true);

        var (_, body) = await Run("long");

        Assert.Equal("running", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("exitCode").ValueKind);
        Assert.Equal("begun\n", body.GetProperty("output").GetString());
        var run = _scripts.RecentRuns.Single();
        run.Stop();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task It_answers_only_while_switched_on()
    {
        await using var service = new TransferService(new Settings { RootFolder = _root, ReceiveOnStart = false, ShortcutPort = 0 });
        Assert.False(service.Settings.ShortcutsEnabled);
        Assert.Null(service.ShortcutPort);

        await service.SetShortcutsAsync(true);
        Use(service.Settings.ShortcutToken);
        var url = $"http://127.0.0.1:{service.ShortcutPort}/folders";
        Assert.Equal(32, service.Settings.ShortcutToken.Length);
        Assert.Equal(HttpStatusCode.OK, (await _phone.GetAsync(url)).StatusCode);

        // A script that still runs must not hold up the switch, which is flipped on the UI thread.
        service.Settings.AllowRemoteScripts = true;
        service.Scripts.Create("wait.cmd", "@ping -n 30 127.0.0.1 >nul");
        service.Scripts.SetRemoteEnabled("wait.cmd", true);
        var waiting = _phone.PostAsJsonAsync(url.Replace("folders", "run"), new { command = "wait" });
        for (var i = 0; i < 100 && service.Scripts.RecentRuns.Count == 0; i++) await Task.Delay(50);

        await service.SetShortcutsAsync(false).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<HttpRequestException>(() => waiting);
        service.Scripts.RecentRuns.Single().Stop();
        await Assert.ThrowsAsync<HttpRequestException>(() => _phone.GetAsync(url));
    }

    [Fact]
    public async Task A_port_in_use_is_reported()
    {
        await using var service = new TransferService(new Settings { RootFolder = _root, ReceiveOnStart = false, ShortcutPort = _server.Port });

        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetShortcutsAsync(true));

        Assert.Contains($"port {_server.Port}", problem.Message);
        Assert.Null(service.ShortcutPort);
    }
}
