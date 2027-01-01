using TCV.Core.Interfaces;

namespace TCV.Network;

/// <summary>
/// A transfer stream that tells its owner, once, when it is closed and whether the transfer ran to its
/// end, so that nothing of it is left on the connection: a download read to the last byte, an upload
/// neither aborted nor failed, and answered by the server after its data connection closed. A connection
/// of its own is then kept for the next transfer (<see cref="TransferConnectionPool{T}"/>); one shared with
/// the panel hands its gate back either way.
/// </summary>
/// <param name="inner">The data connection.</param>
/// <param name="download">Read, as opposed to written.</param>
/// <param name="closed">Told, after everything, whether the connection is left clean.</param>
/// <param name="confirmUpload">
/// Waits for the server's word on the upload that has just closed, and throws when it is not a yes
/// (<see cref="FtpFinalReply"/>). The owner of the connection is told only after it, so nothing else
/// uses the connection in between. A plain no (<see cref="FtpTransferRefusedException"/>) fails the upload
/// but leaves the connection clean. Only an asynchronous close can wait: a synchronous one reports
/// the transfer as unfinished, since the reply is still to come (TRAP-100).
/// </param>
/// <param name="confirmDownload">Waits for the server's word on a download whose data has run out, and throws when it is not a yes.</param>
/// <param name="wholeFile">
/// Whether every byte the server announced has been read. Silence is then no reason to throw the file away:
/// a data connection nobody closes, or a reply that never comes, ends the download all the same (TRAP-115). An explicit no still fails it. The connection is not used again.
/// </param>
internal sealed class TransferStream(
    Stream inner, bool download, Action<bool> closed, Func<Task>? confirmUpload = null, Func<CancellationToken, Task>? confirmDownload = null,
    Func<bool>? wholeFile = null)
    : Stream, IAbortableWriteStream
{
    /// <summary>
    /// How long the server has, once the whole file is here, to close the data connection, and then to reply.
    /// It does both at once; waiting any longer at 100 % looks like a hang.
    /// </summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    private int _closed;
    private bool _reachedEnd;
    private bool _faulted;

    /// <summary>The whole file came, but not the server's word on it, which may still be on its way.</summary>
    public bool EndedInSilence { get; private set; }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public void Abort() => _faulted = true;

    public override void Flush() => Guard(inner.Flush);
    public override Task FlushAsync(CancellationToken ct) => GuardAsync(() => inner.FlushAsync(ct));

    public override int Read(byte[] buffer, int offset, int count)
    {
        // The waits run off this thread: whoever reads synchronously may own a context they would need to come back to.
        var read = !_reachedEnd && count > 0 && wholeFile?.Invoke() == true
            ? Guard(() => Task.Run(() => ReadPastWholeFileAsync(buffer.AsMemory(offset, count), CancellationToken.None)).GetAwaiter().GetResult())
            : Guard(() => inner.Read(buffer, offset, count));
        if (ReachesEnd(read, count) && !EndedInSilence && confirmDownload is not null)
        {
            Task.Run(() => ConfirmDownloadAsync(CancellationToken.None)).GetAwaiter().GetResult();
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        int read;
        try
        {
            read = !_reachedEnd && buffer.Length > 0 && wholeFile?.Invoke() == true
                ? await ReadPastWholeFileAsync(buffer, ct)
                : await inner.ReadAsync(buffer, ct);
        }
        catch
        {
            _faulted = true;
            throw;
        }

        if (ReachesEnd(read, buffer.Length) && !EndedInSilence && confirmDownload is not null)
        {
            await ConfirmDownloadAsync(ct);
        }

        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => Guard(() => inner.Write(buffer, offset, count));

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        try
        {
            await inner.WriteAsync(buffer, ct);
        }
        catch
        {
            _faulted = true;
            throw;
        }
    }

    /// <summary>
    /// True for the first read that asked for something and got nothing: the data has run out. That is
    /// where a download learns whether it is the end of the file or a server giving up, and it says so as
    /// a failed read: by the time the stream is closed, the caller has taken the short copy for the whole.
    /// </summary>
    private bool ReachesEnd(int read, int asked)
    {
        if (read != 0 || asked == 0 || _reachedEnd)
        {
            return false;
        }

        _reachedEnd = true;
        return true;
    }

    /// <summary>
    /// The read after the last byte announced: normally the end, at once. More data means the file has grown,
    /// and is passed on. A connection that stays open or breaks here has nothing left to give.
    /// </summary>
    private async Task<int> ReadPastWholeFileAsync(Memory<byte> buffer, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(CloseWait);
        try
        {
            return await inner.ReadAsync(buffer, patience.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            EndInSilence();
            return 0;
        }
    }

    private void EndInSilence()
    {
        EndedInSilence = true;
        _faulted = true;
    }

    private async Task ConfirmDownloadAsync(CancellationToken ct)
    {
        var whole = wholeFile?.Invoke() == true;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (whole)
        {
            patience.CancelAfter(CloseWait);
        }

        try
        {
            await confirmDownload!(patience.Token);
        }
        catch (FtpTransferRefusedException)
        {
            throw;   // the server has answered: the download failed, the connection is as good as before
        }
        catch (Exception ex) when (whole && !ct.IsCancellationRequested && ex is IOException or OperationCanceledException)
        {
            EndInSilence();
        }
        catch
        {
            _faulted = true;
            throw;
        }
    }

    private T Guard<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch
        {
            _faulted = true;
            throw;
        }
    }

    private void Guard(Action work) => Guard(() =>
    {
        work();
        return true;
    });

    private async Task GuardAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch
        {
            _faulted = true;
            throw;
        }
    }

    /// <summary>
    /// Whether the connection may carry the next transfer: a download was read to the end, an
    /// upload was not cut short. (A data socket reads and writes both ways, so CanRead cannot tell.)
    /// </summary>
    private bool Finished => !_faulted && (!download || _reachedEnd);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // An upload closed this way leaves its reply unread. A download has read its own at the end of the data.
            var finished = Finished && (download || confirmUpload is null);
            try
            {
                inner.Dispose();
            }
            catch
            {
                finished = false;
                throw;
            }
            finally
            {
                Report(finished);
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;   // closed already: the one reply there was has been read
        }

        var finished = Finished;
        try
        {
            await inner.DisposeAsync();
            if (finished && confirmUpload is not null)
            {
                await confirmUpload();
            }
        }
        catch (FtpTransferRefusedException)
        {
            throw;   // the server has answered: the upload failed, the connection is as good as before
        }
        catch
        {
            finished = false;
            throw;
        }
        finally
        {
            Report(finished);
        }

        await base.DisposeAsync();
    }

    private void Report(bool finished)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            closed(finished);
        }
    }
}
