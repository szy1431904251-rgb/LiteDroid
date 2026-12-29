using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using PlayEmulatorLauncher.Services;
using Xunit;

namespace PlayEmulatorLauncher.Tests;

public sealed class OneClickInstallerTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private sealed class ThrowingStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;

        public ThrowingStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= _data.Length)
            {
                throw new IOException("simulated connection drop");
            }
            var toCopy = Math.Min(buffer.Length, _data.Length - _pos);
            _data.AsMemory(_pos, toCopy).CopyTo(buffer);
            _pos += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void TryParseAdoptiumAssetJson_ExtractsZipAndSha256()
    {
        var sha = new string('a', 64);
        var json = $$"""
        [
          {
            "binary": {
              "package": {
                "link": "https://github.com/adoptium/temurin17-binaries/releases/download/jdk-17/OpenJDK17.zip",
                "checksum": "{{sha.ToUpperInvariant()}}"
              }
            }
          }
        ]
        """;

        var ok = OneClickInstaller.TryParseAdoptiumAssetJson(json, out var url, out var hash);
        Assert.True(ok);
        Assert.EndsWith(".zip", url);
        Assert.Equal(sha, hash);
    }

    [Fact]
    public void TryParseAdoptiumAssetJson_RejectsInvalidChecksum()
    {
        const string json = """
        [{"binary":{"package":{"link":"https://example.com/jdk.zip","checksum":"not-hex"}}}]
        """;
        Assert.False(OneClickInstaller.TryParseAdoptiumAssetJson(json, out _, out _));
    }

    [Fact]
    public void TryParseCmdToolsFromRepoXml_SelectsHighestValidRevisionWithChecksum()
    {
        var sha1Old = new string('1', 40);
        var sha1New = new string('2', 40);
        var sha256Newest = new string('3', 64);
        var xml = $"""
        <sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repository/3">
          <remotePackage path="cmdline-tools;1.0">
            <archives><archive><complete>
              <checksum type="sha1">{sha1Old}</checksum>
              <url>commandlinetools-win-6200805_latest.zip</url>
            </complete></archive></archives>
          </remotePackage>
          <remotePackage path="cmdline-tools;12.0">
            <archives><archive><complete>
              <checksum type="sha1">{sha1New}</checksum>
              <url>commandlinetools-win-11076708_latest.zip</url>
            </complete></archive></archives>
          </remotePackage>
          <remotePackage path="cmdline-tools;16.0">
            <archives><archive><complete>
              <checksum type="sha256">{sha256Newest}</checksum>
              <url>commandlinetools-win-12266719_latest.zip</url>
            </complete></archive></archives>
          </remotePackage>
        </sdk:sdk-repository>
        """;

        var ok = OneClickInstaller.TryParseCmdToolsFromRepoXml(xml, out var url, out var hash, out var algo);
        Assert.True(ok);
        Assert.Equal("https://dl.google.com/android/repository/commandlinetools-win-12266719_latest.zip", url);
        Assert.Equal(sha256Newest, hash);
        Assert.Equal("sha256", algo);
    }

    [Fact]
    public async Task VerifyFileHashAsync_PassesOnMatchAndDeletesOnMismatch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-hash-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var file = Path.Combine(tempDir, "payload.bin");
            var bytes = Encoding.UTF8.GetBytes("hello-android-emulator");
            await File.WriteAllBytesAsync(file, bytes);

            var expectedSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await OneClickInstaller.VerifyFileHashAsync(file, expectedSha256, "sha256", CancellationToken.None);
            Assert.True(File.Exists(file));

            var expectedSha1 = Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
            await OneClickInstaller.VerifyFileHashAsync(file, expectedSha1, "sha1", CancellationToken.None);
            Assert.True(File.Exists(file));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                OneClickInstaller.VerifyFileHashAsync(file, new string('0', 64), "sha256", CancellationToken.None));
            Assert.False(File.Exists(file));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFileWithClientAsync_ResumesWithIfRangeETag()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-dl-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("0123456789abcdef", 64)));
            const int splitAt = 400;
            const string etag = "\"abc-123\"";
            var callCount = 0;

            string? secondRange = null;
            string? secondIfRange = null;

            var handler = new StubHttpMessageHandler((req, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ThrowingStream(payload[..splitAt])),
                    };
                    resp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
                    resp.Content.Headers.ContentLength = payload.Length;
                    return Task.FromResult(resp);
                }

                secondRange = req.Headers.Range?.ToString();
                secondIfRange = req.Headers.IfRange?.ToString();
                var rest = payload[splitAt..];
                var resumeResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(rest),
                };
                resumeResp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
                resumeResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(splitAt, payload.Length - 1, payload.Length);
                resumeResp.Content.Headers.ContentLength = rest.Length;
                return Task.FromResult(resumeResp);
            });

            using var client = new HttpClient(handler);
            var dst = Path.Combine(tempDir, "archive.zip");
            await OneClickInstaller.DownloadFileWithClientAsync(client, "https://example.com/archive.zip", dst, null, CancellationToken.None);

            Assert.Equal(2, callCount);
            Assert.Equal($"bytes={splitAt}-", secondRange);
            Assert.Equal(etag, secondIfRange);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dst));
            Assert.False(File.Exists(dst + ".part.meta"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFileWithClientAsync_RestartsCleanlyOnStaleETag200()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-dl-stale-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldPayload = Encoding.UTF8.GetBytes("OLD-CONTENT-PREFIX-");
            var newPayload = Encoding.UTF8.GetBytes("BRAND-NEW-COMPLETE-FILE-BODY");
            var callCount = 0;

            var handler = new StubHttpMessageHandler((req, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ThrowingStream(oldPayload)),
                    };
                    resp.Headers.ETag = EntityTagHeaderValue.Parse("\"v1\"");
                    resp.Content.Headers.ContentLength = 1000;
                    return Task.FromResult(resp);
                }

                // Simulate server rejecting stale If-Range by returning 200 OK with full new file.
                Assert.Equal("\"v1\"", req.Headers.IfRange?.ToString());
                var freshResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(newPayload),
                };
                freshResp.Headers.ETag = EntityTagHeaderValue.Parse("\"v2\"");
                freshResp.Content.Headers.ContentLength = newPayload.Length;
                return Task.FromResult(freshResp);
            });

            using var client = new HttpClient(handler);
            var dst = Path.Combine(tempDir, "archive.zip");
            await OneClickInstaller.DownloadFileWithClientAsync(client, "https://example.com/archive.zip", dst, null, CancellationToken.None);

            Assert.Equal(2, callCount);
            Assert.Equal(newPayload, await File.ReadAllBytesAsync(dst));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FormatCmdBatchArguments_QuotesArgsAndRejectsNewlines()
    {
        var formatted = OneClickInstaller.FormatCmdBatchArguments(
            @"D:\My SDK\cmdline-tools\latest\bin\sdkmanager.bat",
            ["--sdk_root=D:\\My SDK", "--install", "system-images;android-34;google_apis_playstore;x86_64"]);

        Assert.Equal(
            "/S /C \"\"D:\\My SDK\\cmdline-tools\\latest\\bin\\sdkmanager.bat\" \"--sdk_root=D:\\My SDK\" \"--install\" \"system-images;android-34;google_apis_playstore;x86_64\"\"",
            formatted);

        Assert.Throws<ArgumentException>(() =>
            OneClickInstaller.FormatCmdBatchArguments("sdkmanager.bat", ["bad\narg"]));
    }

    [Fact]
    public void FindCmdToolsRoot_LocatesSdkManagerInNestedFolder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pel-root-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var binDir = Path.Combine(tempDir, "custom-wrapper", "bin");
            Directory.CreateDirectory(binDir);
            File.WriteAllText(Path.Combine(binDir, "sdkmanager.bat"), "@echo off");

            var found = OneClickInstaller.FindCmdToolsRoot(tempDir);
            Assert.Equal(Path.Combine(tempDir, "custom-wrapper"), found);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractSdkErrorHint_PrefersErrorLines()
    {
        var hint = OneClickInstaller.ExtractSdkErrorHint(
        [
            "Loading package information...",
            "java.net.SocketTimeoutException: Connect timed out",
            "Done.",
        ]);
        Assert.Equal("java.net.SocketTimeoutException: Connect timed out", hint);
    }
}
