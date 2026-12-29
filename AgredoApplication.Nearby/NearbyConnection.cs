using System.Buffers.Binary;
using System.Text;

namespace AgredoApplication.Nearby;

/// <summary>One thing that a device sent.</summary>
/// <param name="Topic">Chosen by the app, for example <c>backup</c>.</param>
/// <param name="Length">Size of the content in bytes.</param>
/// <param name="Content">Comes from the network while it is read. Only valid until the next <see cref="NearbyConnection.ReceiveAsync"/>.</param>
public sealed record NearbyMessage(string Topic, long Length, Stream Content)
{
    /// <summary>Reads all of it into memory.</summary>
    /// <param name="maximumBytes">Protects against a message that would fill the memory.</param>
    public async Task<byte[]> ReadAllAsync(int maximumBytes = 16 * 1024 * 1024, CancellationToken cancellation = default)
    {
        if (Length > maximumBytes)
        {
            throw new InvalidDataException($"The message has {Length} bytes, more than the {maximumBytes} that are allowed.");
        }

        var bytes = new byte[Length];
        await Content.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return bytes;
    }
}

/// <summary>
/// An encrypted connection between two paired devices. Both sides can send at any time. One message is received at a
/// time.
/// </summary>
public sealed class NearbyConnection : IAsyncDisposable
{
    private const int MaximumTopicBytes = 256;
    private const int BufferBytes = 64 * 1024;

    private readonly Stream stream;
    private readonly IDisposable socket;
    private readonly SemaphoreSlim sending = new(1, 1);
    private ContentStream? current;
    private int isClosed;

    internal NearbyConnection(NearbyDevice device, Stream stream, IDisposable socket)
    {
        Device = device;
        this.stream = stream;
        this.socket = socket;
    }

    /// <summary>Who is on the other side. This is certain.</summary>
    public NearbyDevice Device { get; }

    public async Task SendAsync(string topic, ReadOnlyMemory<byte> content, CancellationToken cancellation = default)
    {
        using var memory = new MemoryStream(content.ToArray(), writable: false);
        await SendAsync(topic, memory, content.Length, null, cancellation).ConfigureAwait(false);
    }

    /// <summary>Sends a file or anything else that is too large for the memory.</summary>
    /// <param name="content">Has to know its length.</param>
    /// <param name="progress">Reports the bytes sent so far.</param>
    public Task SendAsync(string topic, Stream content, IProgress<long>? progress = null, CancellationToken cancellation = default) =>
        SendAsync(topic, content, content.Length - content.Position, progress, cancellation);

    /// <summary>Waits for the next message. What is left of the previous one is skipped.</summary>
    /// <returns>Null when the other side has closed the connection.</returns>
    public async Task<NearbyMessage?> ReceiveAsync(CancellationToken cancellation = default)
    {
        try
        {
            if (current is { } previous)
            {
                await previous.SkipAsync(cancellation).ConfigureAwait(false);
            }

            var start = new byte[sizeof(ushort)];
            var read = await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancellation).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            var topicLength = BinaryPrimitives.ReadUInt16BigEndian(start);
            if (read < start.Length || topicLength is 0 or > MaximumTopicBytes)
            {
                throw Protocol.Broken();
            }

            var header = new byte[topicLength + sizeof(long)];
            await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(topicLength));
            if (length < 0)
            {
                throw Protocol.Broken();
            }

            current = new ContentStream(stream, length);
            return new NearbyMessage(Encoding.UTF8.GetString(header, 0, topicLength), length, current);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            throw Lost(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref isClosed, 1) != 0)
        {
            return;
        }

        try
        {
            if (stream is System.Net.Security.SslStream tls)
            {
                await tls.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            // The other side was faster.
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        socket.Dispose();
    }

    private async Task SendAsync(string topic, Stream content, long length, IProgress<long>? progress, CancellationToken cancellation)
    {
        var name = Encoding.UTF8.GetBytes(topic);
        if (name.Length is 0 or > MaximumTopicBytes)
        {
            throw new ArgumentException($"A topic has 1 to {MaximumTopicBytes} bytes.", nameof(topic));
        }

        await sending.WaitAsync(cancellation).ConfigureAwait(false);
        var isComplete = false;
        try
        {
            var header = new byte[sizeof(ushort) + name.Length + sizeof(long)];
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)name.Length);
            name.CopyTo(header, sizeof(ushort));
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(sizeof(ushort) + name.Length), length);
            await stream.WriteAsync(header, cancellation).ConfigureAwait(false);

            var buffer = new byte[BufferBytes];
            for (long sent = 0; sent < length;)
            {
                var read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - sent)), cancellation).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The content is shorter than it said.");
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                sent += read;
                progress?.Report(sent);
            }

            await stream.FlushAsync(cancellation).ConfigureAwait(false);
            isComplete = true;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or IOException and not EndOfStreamException)
        {
            throw Lost(exception);
        }
        finally
        {
            sending.Release();
            if (!isComplete)
            {
                // Half a message was sent. The other side could not tell where the next one starts.
                await DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static NearbyException Lost(Exception inner) => new(NearbyError.ConnectionLost, "The connection to the other device broke off.", inner);

    /// <summary>The part of the connection that belongs to one message.</summary>
    private sealed class ContentStream(Stream source, long length) : Stream
    {
        private long remaining = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get; } = length;

        public override long Position
        {
            get => Length - remaining;
            set => throw new NotSupportedException();
        }

        public async Task SkipAsync(CancellationToken cancellation)
        {
            var buffer = new byte[BufferBytes];
            while (remaining > 0)
            {
                await ReadAsync(buffer, cancellation).ConfigureAwait(false);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (remaining == 0 || buffer.Length == 0)
            {
                return 0;
            }

            var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellation).ConfigureAwait(false);
            return Count(read);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellation) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellation).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            remaining == 0 || count == 0 ? 0 : Count(source.Read(buffer, offset, (int)Math.Min(count, remaining)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Without this a broken connection would look like the end of the message.
        private int Count(int read)
        {
            if (read == 0)
            {
                throw new EndOfStreamException("The connection ended in the middle of a message.");
            }

            remaining -= read;
            return read;
        }
    }
}
