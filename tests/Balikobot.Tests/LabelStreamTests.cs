using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Balikobot.Codes;

namespace Balikobot.Tests;

public class LabelStreamTests
{
    private const string BaseUrl = "http://127.0.0.1:43123";
    private const int LabelLimit = 4 * 1024 * 1024;

    [Fact]
    public async Task DownloadLabelToWritesTheBodyAndReturnsTheMetadata()
    {
        var pdf = "%PDF-1.4 streamed label"u8.ToArray();
        var handler = new FakeHandler(_ => Bytes(
            pdf,
            "application/pdf",
            "attachment; filename=\"label-42.pdf\""));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadLabelToAsync($"{BaseUrl}/labels/2026/label.pdf", destination);

        Assert.Equal(pdf, destination.ToArray());
        Assert.Equal("label-42.pdf", download.Filename);
        Assert.Equal("application/pdf", download.MediaType);
        Assert.Single(handler.Requests);
        Assert.False(handler.Requests[0].Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task DownloadLabelToNamesTheFileFromTheUrlWithoutADisposition()
    {
        var zpl = "^XA^FO50,50^FDLABEL^FS^XZ"u8.ToArray();
        var handler = new FakeHandler(_ => Bytes(zpl, "application/zpl"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadLabelToAsync($"{BaseUrl}/labels/label.zpl", destination);

        Assert.Equal(zpl, destination.ToArray());
        Assert.Equal("label.zpl", download.Filename);
        Assert.Equal("application/zpl", download.MediaType);
    }

    [Fact]
    public async Task DownloadLabelToFallsBackToTheMediaTypeForADirectoryUrl()
    {
        var pdf = "%PDF-1.4 label"u8.ToArray();
        var handler = new FakeHandler(_ => Bytes(pdf, "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadLabelToAsync($"{BaseUrl}/labels/", destination);

        Assert.Equal(pdf, destination.ToArray());
        Assert.Equal("label.pdf", download.Filename);
    }

    [Fact]
    public async Task DownloadLabelToNeverReturnsAPathInTheFilename()
    {
        var pdf = "%PDF-1.4 label"u8.ToArray();
        var handler = new FakeHandler(_ => Bytes(
            pdf,
            "application/pdf",
            "attachment; filename=\"../../etc/passwd\""));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadLabelToAsync($"{BaseUrl}/labels.bin", destination);

        Assert.Equal("passwd", download.Filename);
    }

    [Fact]
    public async Task DownloadLabelToRejectsAForeignHostBeforeWriting()
    {
        var handler = new FakeHandler(_ => Bytes("%PDF-1.4 label"u8.ToArray(), "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync("https://hostile.example.test/label.pdf", destination));

        Assert.Equal(BalikobotError.InvalidRequest, exception.Error);
        Assert.Equal(0, destination.Length);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadLabelToValidatesThePrefixBeforeWriting()
    {
        var cases = new (string Name, byte[] Body, string MediaType)[]
        {
            ("wrong magic", "not a pdf"u8.ToArray(), "application/pdf"),
            ("short prefix", "%PD"u8.ToArray(), "application/pdf"),
            ("empty body", [], "application/pdf"),
            ("zip for one label", "PK\x03\x04archive"u8.ToArray(), "application/zip"),
        };

        foreach (var (name, body, mediaType) in cases)
        {
            var handler = new FakeHandler(_ => Bytes(body, mediaType));
            using var httpClient = new HttpClient(handler);
            using var client = CreateClient(httpClient);
            using var destination = new MemoryStream();

            var exception = await Assert.ThrowsAsync<BalikobotException>(
                () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

            Assert.Equal(BalikobotError.InvalidResponse, exception.Error);
            Assert.Equal(0, destination.Length);
        }
    }

    [Fact]
    public async Task DownloadLabelToRejectsAnUnexpectedContentType()
    {
        var handler = new FakeHandler(_ => Bytes("<html></html>"u8.ToArray(), "text/html"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

        Assert.Equal(BalikobotError.InvalidResponse, exception.Error);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task DownloadLabelToStopsAtTheLabelLimit()
    {
        var oversized = new byte[LabelLimit + 1];
        "%PDF-"u8.CopyTo(oversized);
        var handler = new FakeHandler(_ => Bytes(oversized, "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

        Assert.Equal(BalikobotError.InvalidResponse, exception.Error);
        Assert.InRange(destination.Length, 1, LabelLimit);
    }

    [Fact]
    public async Task DownloadLabelToAcceptsABodyAtTheLabelLimit()
    {
        var exact = new byte[LabelLimit];
        "%PDF-"u8.CopyTo(exact);
        exact.AsSpan(5).Fill((byte)'a');
        var handler = new FakeHandler(_ => Bytes(exact, "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination);

        Assert.Equal(LabelLimit, destination.Length);
        Assert.Equal("application/pdf", download.MediaType);
    }

    [Fact]
    public async Task DownloadLabelToReportsAWriterFailure()
    {
        var handler = new FakeHandler(_ => Bytes("%PDF-1.4 label"u8.ToArray(), "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new FailingWriteStream(0);

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

        Assert.Equal(BalikobotError.Write, exception.Error);
        Assert.Equal(0, destination.Received.Length);
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Equal("target closed", exception.InnerException!.Message);
    }

    [Fact]
    public async Task DownloadLabelToReportsAWriterFailureAfterThePrefix()
    {
        var body = new byte[4096];
        "%PDF-1.4 "u8.CopyTo(body);
        body.AsSpan(9).Fill((byte)'a');
        var handler = new FakeHandler(_ => Bytes(body, "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new FailingWriteStream("%PDF-"u8.Length);

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

        Assert.Equal(BalikobotError.Write, exception.Error);
        Assert.Equal("%PDF-"u8.Length, destination.Received.Length);
    }

    [Fact]
    public async Task DownloadLabelToMapsAMidStreamFailureToUnavailable()
    {
        var partial = "%PDF-1.4 partial"u8.ToArray();
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingReadStream(partial)),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            return response;
        });
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination));

        Assert.Equal(BalikobotError.Unavailable, exception.Error);
        Assert.Equal(partial, destination.ToArray());
    }

    [Fact]
    public async Task DownloadLabelToPropagatesCancellation()
    {
        var handler = new FakeHandler(_ => Bytes("%PDF-1.4 label"u8.ToArray(), "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", destination, source.Token));

        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task DownloadLabelToRejectsANullDestination()
    {
        var handler = new FakeHandler(_ => Bytes("%PDF-1.4 label"u8.ToArray(), "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadLabelToAsync($"{BaseUrl}/labels/label.pdf", null!));

        Assert.Equal(BalikobotError.InvalidRequest, exception.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadBatchLabelsToStreamsTheZipArchive()
    {
        var archive = "PK\x03\x04zip archive bytes"u8.ToArray();
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath == "/ppl/labels"
            ? Json($$"""{"status":200,"labels_url":"{{BaseUrl}}/"}""")
            : Bytes(archive, "application/zip"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadBatchLabelsToAsync(
            CarrierCode.PPL,
            ["add-ppl-1", "add-ppl-2"],
            destination);

        Assert.Equal(archive, destination.ToArray());
        Assert.Equal("labels.zip", download.Filename);
        Assert.Equal("application/zip", download.MediaType);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("/ppl/labels", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("/", handler.Requests[1].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task DownloadBatchLabelsToUsesTheDispositionFilename()
    {
        var archive = "PK\x03\x04zip archive bytes"u8.ToArray();
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath == "/ppl/labels"
            ? Json($$"""{"status":200,"labels_url":"{{BaseUrl}}/labels"}""")
            : Bytes(archive, "application/zip", "attachment; filename=\"batch-7.zip\""));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadBatchLabelsToAsync(
            CarrierCode.PPL,
            ["add-ppl-1", "add-ppl-2"],
            destination);

        Assert.Equal("batch-7.zip", download.Filename);
        Assert.Equal("application/zip", download.MediaType);
    }

    [Fact]
    public async Task DownloadBatchLabelsToStreamsASinglePdf()
    {
        var pdf = "%PDF-1.4 single label"u8.ToArray();
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath == "/ppl/labels"
            ? Json($$"""{"status":200,"labels_url":"{{BaseUrl}}/labels/label.pdf"}""")
            : Bytes(pdf, "application/pdf"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var download = await client.DownloadBatchLabelsToAsync(
            CarrierCode.PPL,
            ["add-ppl-1"],
            destination);

        Assert.Equal(pdf, destination.ToArray());
        Assert.Equal("label.pdf", download.Filename);
        Assert.Equal("application/pdf", download.MediaType);
    }

    [Fact]
    public async Task DownloadBatchLabelsToValidatesTheIdsBeforeWriting()
    {
        var handler = new FakeHandler(_ => Json("{}"));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var cases = new (string Name, IReadOnlyList<string> Ids)[]
        {
            ("missing ids", []),
            ("empty id", [""]),
            ("invalid id", ["bad\nid"]),
        };

        foreach (var (name, ids) in cases)
        {
            var exception = await Assert.ThrowsAsync<BalikobotException>(
                () => client.DownloadBatchLabelsToAsync(CarrierCode.PPL, ids, destination));

            Assert.Equal(BalikobotError.InvalidRequest, exception.Error);
        }

        Assert.Equal(0, destination.Length);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadBatchLabelsToRejectsAForeignLabelHostWithoutWriting()
    {
        var handler = new FakeHandler(_ => Json(
            """{"status":200,"labels_url":"https://evil.example/labels.zip"}"""));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<BalikobotException>(
            () => client.DownloadBatchLabelsToAsync(
                CarrierCode.PPL,
                ["add-ppl-1", "add-ppl-2"],
                destination));

        Assert.Equal(BalikobotError.InvalidResponse, exception.Error);
        Assert.Equal(0, destination.Length);
        Assert.Single(handler.Requests);
    }

    private static BalikobotClient CreateClient(HttpClient httpClient)
    {
        return new BalikobotClient(new BalikobotConfig
        {
            BaseUrl = BaseUrl,
            User = "api-user",
            ApiKey = "provider-secret",
            HttpClient = httpClient,
        });
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private static HttpResponseMessage Bytes(
        byte[] body,
        string mediaType,
        string? disposition = null,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        if (disposition is not null)
        {
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", disposition);
        }

        return response;
    }

    private sealed class FailingReadStream : Stream
    {
        private readonly byte[] _body;
        private int _position;

        internal FailingReadStream(byte[] body)
        {
            _body = body;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Deliver(buffer.AsSpan(offset, count));
            return read;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Deliver(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        private int Deliver(Span<byte> buffer)
        {
            if (_position >= _body.Length)
            {
                throw new IOException("connection lost");
            }

            var count = Math.Min(buffer.Length, _body.Length - _position);
            _body.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class FailingWriteStream : Stream
    {
        private readonly long _allowed;

        internal FailingWriteStream(long allowed)
        {
            _allowed = allowed;
        }

        internal MemoryStream Received { get; } = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => Received.Length;

        public override long Position
        {
            get => Received.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Fail(count);
            Received.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Fail(buffer.Length);
            Received.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Fail(int count)
        {
            if (Received.Length + count > _allowed)
            {
                throw new IOException("target closed");
            }
        }
    }
}
