using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Youthnic.Desktop.Services;

namespace Youthnic.Desktop.Tests;

public class UpdateCheckerDownloadTests : IDisposable
{
    private readonly string _tempDir;
    private readonly UpdateChecker _checker =
        new(System.Windows.Threading.Dispatcher.CurrentDispatcher);

    public UpdateCheckerDownloadTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(), "youthnic-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    private string Destination => Path.Combine(_tempDir, UpdateChecker.SetupAssetName);

    [Fact]
    public async Task EnsureInstallerForReleaseAsync_ReplacesOlderDownloadedInstaller()
    {
        var oldPayload = CreatePayload(seed: 1);
        var newPayload = CreatePayload(seed: 2);
        WriteInstaller(Destination, "1.0.24", oldPayload);

        using var server = new LoopbackHttpServer();
        server.Map("/setup.exe", newPayload);
        var release = CreateRelease("1.0.25", server.Url("/setup.exe"));

        var ready = await _checker.EnsureInstallerForReleaseAsync(
            release, Destination, CancellationToken.None);

        Assert.True(ready);
        Assert.Equal(1, server.RequestCount("/setup.exe"));
        Assert.Equal(newPayload, await File.ReadAllBytesAsync(Destination));
        Assert.Equal("1.0.25", (await File.ReadAllTextAsync(Destination + ".version")).Trim());
        Assert.True(UpdateChecker.IsInstallerReady(Destination, "1.0.25"));
    }

    [Fact]
    public async Task EnsureInstallerForReleaseAsync_ReusesMatchingInstaller()
    {
        var payload = CreatePayload(seed: 3);
        WriteInstaller(Destination, "1.0.25", payload);

        using var server = new LoopbackHttpServer();
        server.Map("/setup.exe", CreatePayload(seed: 4));
        var release = CreateRelease("1.0.25", server.Url("/setup.exe"));

        var ready = await _checker.EnsureInstallerForReleaseAsync(
            release, Destination, CancellationToken.None);

        Assert.True(ready);
        Assert.Equal(0, server.RequestCount("/setup.exe"));
        Assert.Equal(payload, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task EnsureInstallerForReleaseAsync_FailedDownload_KeepsOldInstallerAndNoPartFile()
    {
        var oldPayload = CreatePayload(seed: 5);
        WriteInstaller(Destination, "1.0.24", oldPayload);

        using var server = new LoopbackHttpServer();
        server.MapPartial("/setup.exe", new byte[512], declaredBytes: 2 * 1024 * 1024);
        var release = CreateRelease("1.0.25", server.Url("/setup.exe"));

        var ready = await _checker.EnsureInstallerForReleaseAsync(
            release, Destination, CancellationToken.None);

        Assert.False(ready);
        Assert.False(UpdateChecker.IsInstallerReady(Destination, "1.0.25"));
        Assert.Equal(oldPayload, await File.ReadAllBytesAsync(Destination));
        Assert.Equal("1.0.24", (await File.ReadAllTextAsync(Destination + ".version")).Trim());
        Assert.Empty(Directory.GetFiles(_tempDir, "*.part"));
    }

    [Fact]
    public async Task EnsureInstallerForReleaseAsync_DoesNotResurrectOlderInstaller()
    {
        var newPayload = CreatePayload(seed: 6);
        WriteInstaller(Destination, "1.0.25", newPayload);

        using var server = new LoopbackHttpServer();
        server.Map("/old-setup.exe", CreatePayload(seed: 7));
        var oldRelease = CreateRelease("1.0.24", server.Url("/old-setup.exe"));

        var ready = await _checker.EnsureInstallerForReleaseAsync(
            oldRelease, Destination, CancellationToken.None);

        Assert.False(ready);
        Assert.Equal(0, server.RequestCount("/old-setup.exe"));
        Assert.Equal(newPayload, await File.ReadAllBytesAsync(Destination));
        Assert.Equal("1.0.25", (await File.ReadAllTextAsync(Destination + ".version")).Trim());
    }

    [Fact]
    public void IsInstallerReady_RequiresMatchingVersionAndUsableFile()
    {
        var payload = CreatePayload(seed: 8);
        WriteInstaller(Destination, "1.0.24", payload);

        Assert.True(UpdateChecker.IsInstallerReady(Destination, "1.0.24"));
        Assert.False(UpdateChecker.IsInstallerReady(Destination, "1.0.25"));

        File.Delete(Destination + ".version");
        Assert.False(UpdateChecker.IsInstallerReady(Destination, "1.0.24"));
    }

    [Fact]
    public async Task LaunchInstallerAndExitAsync_StaleInstaller_IsRejectedBeforeExitGate()
    {
        WriteInstaller(Destination, "1.0.24", CreatePayload(seed: 9));
        var original = UpdateChecker.ExitAuthorizer;
        var gateCalled = false;
        try
        {
            UpdateChecker.ExitAuthorizer = _ =>
            {
                gateCalled = true;
                return Task.FromResult(true);
            };

            var launched = await UpdateChecker.LaunchInstallerAndExitAsync(
                Destination, "test update", "1.0.25");

            Assert.False(launched);
            Assert.False(gateCalled);
        }
        finally
        {
            UpdateChecker.ExitAuthorizer = original;
        }
    }

    public void Dispose()
    {
        _checker.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static ReleaseInfo CreateRelease(string version, string url) =>
        new(version, $"v{version}", string.Empty, url);

    private static byte[] CreatePayload(int seed)
    {
        var payload = new byte[1024 * 1024 + 8192];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 31 + seed) % 256);
        return payload;
    }

    private static void WriteInstaller(string path, string version, byte[] payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, payload);
        File.WriteAllText(path + ".version", version);
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _acceptLoop;
        private readonly ConcurrentDictionary<string, Response> _responses = new();
        private readonly ConcurrentDictionary<string, int> _requestCounts = new();

        public LoopbackHttpServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private int Port { get; }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public void Map(string path, byte[] payload) =>
            _responses[path] = new Response(payload, payload.Length);

        public void MapPartial(string path, byte[] prefix, long declaredBytes) =>
            _responses[path] = new Response(prefix, declaredBytes);

        public int RequestCount(string path) =>
            _requestCounts.TryGetValue(path, out var count) ? count : 0;

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Best-effort shutdown.
            }
            _stop.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().WaitAsync(_stop.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(
                        stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false,
                        bufferSize: 1024, leaveOpen: true);

                    var requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(requestLine)) return;

                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                    {
                        // Drain request headers.
                    }

                    var parts = requestLine.Split(' ');
                    var path = parts.Length > 1 ? parts[1] : "/";
                    _requestCounts.AddOrUpdate(path, 1, (_, count) => count + 1);

                    if (!_responses.TryGetValue(path, out var response))
                    {
                        var notFound = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(notFound);
                        return;
                    }

                    var header = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\n" +
                        $"Content-Length: {response.DeclaredBytes}\r\n" +
                        "Content-Type: application/octet-stream\r\n" +
                        "Connection: close\r\n\r\n");
                    await stream.WriteAsync(header);
                    await stream.WriteAsync(response.Body);
                    await stream.FlushAsync();
                }
                catch
                {
                    // The client may disconnect early; the test asserts the resulting file state.
                }
            }
        }

        private sealed record Response(byte[] Body, long DeclaredBytes);
    }
}