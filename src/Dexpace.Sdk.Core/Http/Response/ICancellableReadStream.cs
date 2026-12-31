// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics.CodeAnalysis;

namespace Dexpace.Sdk.Core.Http.Response;

/// <summary>
/// Optional capability interface implemented by a transport's response body <see cref="Stream"/> so synchronous reads
/// honour a <see cref="CancellationToken"/> even while blocked on I/O (<c>TRANSPORT-7</c>, #148, #185).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Stream.Read(Span{byte})"/> takes no <see cref="CancellationToken"/>, so Core's synchronous body readers
/// (<see cref="ResponseBody.ReadAsBytes(CancellationToken)"/>, <see cref="ResponseBody.ReadAsString(CancellationToken)"/>,
/// <see cref="Serialization.ResponseBodySerdeExtensions.ReadValue{T}(ResponseBody, Serialization.ISerde, CancellationToken)"/>,
/// and the bounded error-body capture) check whether an opened response stream implements this interface and, when it
/// does, call <see cref="Read(Span{byte}, CancellationToken)"/> instead of <see cref="Stream.Read(Span{byte})"/>.
/// </para>
/// <para>
/// <b>Contract.</b> When <c>cancellationToken</c> is already signalled or fires while the read is blocked on
/// I/O, the implementation must end the read promptly and throw an <see cref="OperationCanceledException"/> carrying
/// <c>cancellationToken</c>. Implementations must never dispose a pooled native response (such as an
/// <c>HttpResponseMessage</c> over HTTP/1.x) from another thread to unblock the read: abort the underlying connection or
/// stream from the reader's own path so the connection cannot be drained and returned to a pool while the reader is still
/// attached (<c>TRANSPORT-25</c>, #181).
/// </para>
/// </remarks>
[SuppressMessage("Naming", "CA1711", Justification = "Transport SPI capability interface implemented by System.IO.Stream subclasses to support cancellable synchronous reads.")]
public interface ICancellableReadStream
{
    /// <summary>
    /// Reads a sequence of bytes from the current stream into <paramref name="buffer"/>, honouring
    /// <paramref name="cancellationToken"/> even while blocked on I/O.
    /// </summary>
    /// <param name="buffer">A region of memory to write bytes into.</param>
    /// <param name="cancellationToken">A token that cancels the read promptly, including while blocked on I/O.</param>
    /// <returns>
    /// The total number of bytes read into <paramref name="buffer"/>, or <c>0</c> if the end of the stream has been
    /// reached (or <paramref name="buffer"/> is empty).
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was signalled before or during the read. The thrown exception carries
    /// <paramref name="cancellationToken"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The stream was disposed.</exception>
    /// <exception cref="IOException">An I/O error occurred while reading and <paramref name="cancellationToken"/> was not signalled.</exception>
    int Read(Span<byte> buffer, CancellationToken cancellationToken);
}
