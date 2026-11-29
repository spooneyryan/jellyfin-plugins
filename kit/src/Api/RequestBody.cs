using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Kit.Api;

/// <summary>
/// Reads a request body an action takes raw (an import file, a body a plugin parses itself), never past a limit.
/// </summary>
/// <remarks>
/// A body is refused as too large in three ways, and all three end the same here: a declared
/// <c>Content-Length</c> over the limit (nothing is read), more bytes than the limit arriving (a chunked body, or a
/// wrong length), and Kestrel stopping the read at the route's <c>[RequestSizeLimit]</c> with a 413
/// <see cref="BadHttpRequestException"/>. <see cref="ReadAsync(HttpRequest, long, CancellationToken, string?, string?)"/>
/// and <see cref="CopyToAsync"/> answer with a 413 <see cref="PluginException"/>, which
/// <see cref="PluginExceptionFilterAttribute"/> turns into ProblemDetails; <see cref="TryReadAsync"/> gives
/// <c>null</c> instead, for an endpoint that drops such a body without an error of its own.
/// </remarks>
internal static class RequestBody
{
    /// <summary>The 413 message when the caller gives none.</summary>
    public const string TooLargeMessage = "The request is too large.";

    // The most read at once: Stream.CopyTo's size, below the large object heap's threshold.
    private const int ChunkBytes = 81920;

    /// <summary>
    /// Reads the whole body, at most <paramref name="maxBytes"/>.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxBytes">The most bytes the body may have.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <param name="tooLargeMessage">The 413's message; <see cref="TooLargeMessage"/> by default.</param>
    /// <param name="tooLargeCode">The 413's <c>code</c>, when the plugin's page tells such an answer apart.</param>
    /// <returns>The body's bytes; none for an empty body.</returns>
    /// <exception cref="PluginException">413: the body is over the limit.</exception>
    public static Task<byte[]> ReadAsync(HttpRequest request, long maxBytes, CancellationToken cancellationToken, string? tooLargeMessage = null, string? tooLargeCode = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ReadAsync(request.Body, request.ContentLength, maxBytes, cancellationToken, tooLargeMessage, tooLargeCode);
    }

    /// <summary>
    /// Reads a whole body given as its stream and declared length, at most <paramref name="maxBytes"/>.
    /// </summary>
    /// <param name="body">The body (<c>Request.Body</c>).</param>
    /// <param name="declaredLength">The request's <c>Content-Length</c>, or <c>null</c> without one.</param>
    /// <param name="maxBytes">The most bytes the body may have.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <param name="tooLargeMessage">The 413's message; <see cref="TooLargeMessage"/> by default.</param>
    /// <param name="tooLargeCode">The 413's <c>code</c>, or <c>null</c>.</param>
    /// <returns>The body's bytes; none for an empty body.</returns>
    /// <exception cref="PluginException">413: the body is over the limit.</exception>
    public static async Task<byte[]> ReadAsync(Stream body, long? declaredLength, long maxBytes, CancellationToken cancellationToken, string? tooLargeMessage = null, string? tooLargeCode = null)
    {
        using var buffer = new MemoryStream();
        await CopyToAsync(body, declaredLength, buffer, maxBytes, cancellationToken, tooLargeMessage, tooLargeCode).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>
    /// Reads the whole body, or gives <c>null</c> when it is over <paramref name="maxBytes"/>: for an endpoint that
    /// answers such a body itself (the ClientHealth reports any signed-in user may post).
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxBytes">The most bytes the body may have.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The body's bytes, or <c>null</c> when it is over the limit.</returns>
    public static async Task<byte[]?> TryReadAsync(HttpRequest request, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var buffer = new MemoryStream();
        var (_, tooLarge, _) = await CopyCoreAsync(request.Body, request.ContentLength, buffer, maxBytes, cancellationToken).ConfigureAwait(false);
        return tooLarge ? null : buffer.ToArray();
    }

    /// <summary>
    /// Copies a body to a stream (a file, for a body too large to hold in memory), at most <paramref name="maxBytes"/>.
    /// What was written before the limit was passed stays in <paramref name="target"/>; the caller discards it.
    /// </summary>
    /// <param name="body">The body (<c>Request.Body</c>).</param>
    /// <param name="declaredLength">The request's <c>Content-Length</c>, or <c>null</c> without one.</param>
    /// <param name="target">Where the bytes go.</param>
    /// <param name="maxBytes">The most bytes the body may have.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    /// <param name="tooLargeMessage">The 413's message; <see cref="TooLargeMessage"/> by default.</param>
    /// <param name="tooLargeCode">The 413's <c>code</c>, or <c>null</c>.</param>
    /// <returns>How many bytes were copied.</returns>
    /// <exception cref="PluginException">413: the body is over the limit.</exception>
    public static async Task<long> CopyToAsync(Stream body, long? declaredLength, Stream target, long maxBytes, CancellationToken cancellationToken, string? tooLargeMessage = null, string? tooLargeCode = null)
    {
        var (copied, tooLarge, cause) = await CopyCoreAsync(body, declaredLength, target, maxBytes, cancellationToken).ConfigureAwait(false);
        if (tooLarge)
        {
            throw new PluginException(PluginErrorKind.PayloadTooLarge, tooLargeMessage ?? TooLargeMessage, cause) { Code = tooLargeCode };
        }

        return copied;
    }

    private static async Task<(long Copied, bool TooLarge, Exception? Cause)> CopyCoreAsync(Stream body, long? declaredLength, Stream target, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (declaredLength > maxBytes)
        {
            return (0, true, null);
        }

        // One byte past a small limit is enough to see that the body is over it.
        var chunk = new byte[(int)Math.Min(ChunkBytes, maxBytes + 1)];
        long copied = 0;
        try
        {
            int read;
            while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (copied + read > maxBytes)
                {
                    return (copied, true, null);
                }

                await target.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                copied += read;
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (copied, true, ex);
        }

        return (copied, false, null);
    }
}
