using Microsoft.AspNetCore.Http.Features;

namespace SecurityPolicy.Api.Security;

/// <summary>
/// Marks an endpoint that may receive a body larger than the default request limit (document uploads, evaluation
/// datasets). Without a size, the endpoint keeps the server maximum (upload limit + 1 MiB).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class LargeRequestBodyAttribute(long maximumBytes = 0) : Attribute
{
    public long MaximumBytes { get; } = maximumBytes;
}

/// <summary>
/// Phase 5 (finding F1): Kestrel's maximum must allow uploads, so every other endpoint is lowered to a small default
/// before its body is read. Runs after routing, so the endpoint's metadata is known. Enforcement does not depend on
/// the server: a declared Content-Length above the limit is refused with 413 before anything is read, the server's
/// own limit is lowered where it can be, and otherwise the body is wrapped in a counting stream.
/// </summary>
public static class RequestBodyLimits
{
    public const long DefaultMaximumBytes = 1024 * 1024;

    public static IApplicationBuilder UseRequestBodyLimits(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            LargeRequestBodyAttribute? large = context.GetEndpoint()?.Metadata.GetMetadata<LargeRequestBodyAttribute>();
            long? limit = large is null ? DefaultMaximumBytes : large.MaximumBytes > 0 ? large.MaximumBytes : null;
            if (limit is { } maximum)
            {
                if (context.Request.ContentLength > maximum)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }

                IHttpMaxRequestBodySizeFeature? feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false })
                {
                    feature.MaxRequestBodySize = Math.Min(feature.MaxRequestBodySize ?? long.MaxValue, maximum);
                }
                else
                {
                    context.Request.Body = new LengthLimitedStream(context.Request.Body, maximum);
                }
            }

            await next(context);
        });

    /// <summary>Read-only wrapper that fails like Kestrel (413) once more than the limit has been read.</summary>
    private sealed class LengthLimitedStream(Stream inner, long maximum) : Stream
    {
        private long total;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => total; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int read)
        {
            total += read;
            if (total > maximum)
            {
                throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
            }

            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
