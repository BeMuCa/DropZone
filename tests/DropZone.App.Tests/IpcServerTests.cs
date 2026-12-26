using System.IO;
using DropZone.Core;

namespace DropZone.App.Tests;

/// <summary>Shares a collection with every test that sets the static settings folder, so they take turns.</summary>
[Collection("settings folder")]
public sealed class IpcServerTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("dropzone-ipc-").FullName;
    readonly TransferService _service;
    readonly IpcServer _server;

    public IpcServerTests()
    {
        Settings.ConfigDirectoryOverride = _root;
        _service = new TransferService(new Settings { RootFolder = _root, Alias = "ipc-test", ReceiveOnStart = false });
        _server = new IpcServer(_service);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    Task<IpcResponse> Ask(string command, params (string Key, string Value)[] arguments) =>
        _server.ExecuteAsync(new IpcRequest(command, arguments.ToDictionary(a => a.Key, a => a.Value)), default);

    [Theory]
    [InlineData("not an address", "is not an IP address")]
    [InlineData("", "is not an IP address")]
    [InlineData("127.0.0.250", "No LocalSend device answers")]
    public async Task Adding_a_peer_that_is_not_there_says_so(string ip, string expected)
    {
        var answer = await Ask("add_peer", ("ip", ip));

        Assert.False(answer.Ok);
        Assert.Contains(expected, answer.Text);
    }
}
