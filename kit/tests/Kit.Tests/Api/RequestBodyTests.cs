using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Api;

/// <summary>
/// <see cref="RequestBody"/>: a raw body read up to a limit, with a declared length over it, more bytes than it and
/// Kestrel's own 413 all ending as the same 413 <see cref="PluginException"/> (or as <c>null</c> from
/// <see cref="RequestBody.TryReadAsync"/>).
/// </summary>
public sealed class RequestBodyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(200_000)]
    public async Task ABodyWithinTheLimit_IsReadWhole_WithOrWithoutADeclaredLength(int size)
    {
        var bytes = Bytes(size);

        Assert.Equal(bytes, await RequestBody.ReadAsync(Request(bytes, declared: size), 200_000, Ct));
        Assert.Equal(bytes, await RequestBody.ReadAsync(Request(bytes, declared: null), 200_000, Ct));
        Assert.Equal(bytes, await RequestBody.TryReadAsync(Request(bytes, declared: null), 200_000, Ct));
    }

    [Fact]
    public async Task ADeclaredLengthOverTheLimit_Is413_AndNothingIsRead()
    {
        var request = new DefaultHttpContext().Request;
        request.Body = new ThrowingStream(new InvalidOperationException("The body must not be read."));
        request.ContentLength = 65;

        var refused = await Assert.ThrowsAsync<PluginException>(() => RequestBody.ReadAsync(request, 64, Ct));

        Assert.Equal((PluginErrorKind.PayloadTooLarge, RequestBody.TooLargeMessage, null), (refused.Kind, refused.Message, refused.Code));
        Assert.Null(await RequestBody.TryReadAsync(request, 64, Ct));
    }

    [Fact]
    public async Task MoreBytesThanTheLimit_Is413_AlsoWithoutADeclaredLength_AndExactlyTheLimitIsTaken()
    {
        Assert.Equal(64, (await RequestBody.ReadAsync(Request(Bytes(64), declared: null), 64, Ct)).Length);

        var refused = await Assert.ThrowsAsync<PluginException>(() => RequestBody.ReadAsync(Request(Bytes(65), declared: null), 64, Ct));
        Assert.Equal(PluginErrorKind.PayloadTooLarge, refused.Kind);
        Assert.Null(await RequestBody.TryReadAsync(Request(Bytes(65), declared: null), 64, Ct));

        // A length that understates the body doesn't get it past the limit.
        await Assert.ThrowsAsync<PluginException>(() => RequestBody.ReadAsync(Request(Bytes(300_000), declared: 10), 200_000, Ct));
    }

    [Fact]
    public async Task KestrelsOwn413_WhileTheBodyIsRead_IsTheSame413_WithItsCause()
    {
        // What Kestrel throws from the read when the body passes the route's [RequestSizeLimit].
        var kestrel = new BadHttpRequestException("Request body too large. The max request body size is 64 bytes.", StatusCodes.Status413PayloadTooLarge);
        var request = new DefaultHttpContext().Request;
        request.Body = new ThrowingStream(kestrel);

        var refused = await Assert.ThrowsAsync<PluginException>(() => RequestBody.ReadAsync(request, 1000, Ct));

        Assert.Equal((PluginErrorKind.PayloadTooLarge, RequestBody.TooLargeMessage), (refused.Kind, refused.Message));
        Assert.Same(kestrel, refused.InnerException);
        Assert.Null(await RequestBody.TryReadAsync(request, 1000, Ct));
    }

    [Fact]
    public async Task AnotherBadRequest_IsNotThisHelpersToAnswer()
    {
        var other = new BadHttpRequestException("Unexpected end of request content.", StatusCodes.Status400BadRequest);
        var request = new DefaultHttpContext().Request;
        request.Body = new ThrowingStream(other);

        Assert.Same(other, await Assert.ThrowsAsync<BadHttpRequestException>(() => RequestBody.ReadAsync(request, 1000, Ct)));
        Assert.Same(other, await Assert.ThrowsAsync<BadHttpRequestException>(() => RequestBody.TryReadAsync(request, 1000, Ct)));
    }

    [Fact]
    public async Task The413_CarriesThePluginsOwnMessageAndCode_WhenGiven()
    {
        var refused = await Assert.ThrowsAsync<PluginException>(() => RequestBody.ReadAsync(Request(Bytes(65), declared: 65), 64, Ct, "An import file is at most 64 bytes.", "TooLarge"));

        Assert.Equal((PluginErrorKind.PayloadTooLarge, "An import file is at most 64 bytes.", "TooLarge"), (refused.Kind, refused.Message, refused.Code));
    }

    [Fact]
    public async Task CopyTo_WritesTheBodyToAStream_CountsIt_AndStopsAtTheLimit()
    {
        var bytes = Bytes(200_000);
        using var target = new MemoryStream();

        var copied = await RequestBody.CopyToAsync(new MemoryStream(bytes), null, target, 200_000, Ct);

        Assert.Equal(200_000, copied);
        Assert.Equal(bytes, target.ToArray());

        using var partial = new MemoryStream();
        var refused = await Assert.ThrowsAsync<PluginException>(() => RequestBody.CopyToAsync(new MemoryStream(bytes), null, partial, 199_999, Ct, "Too much.", "TooLarge"));
        Assert.Equal((PluginErrorKind.PayloadTooLarge, "Too much.", "TooLarge"), (refused.Kind, refused.Message, refused.Code));
        Assert.True(partial.Length <= 199_999, "Never more than the limit is written.");
    }

    private static byte[] Bytes(int size) => Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();

    private static HttpRequest Request(byte[] body, long? declared)
    {
        var request = new DefaultHttpContext().Request;
        request.Body = new MemoryStream(body);
        request.ContentLength = declared;
        return request;
    }

    // A body whose read fails, as Kestrel's does.
    private sealed class ThrowingStream(Exception exception) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw exception;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw exception;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
