using System.IO;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// A1：把分离期间的回放日志垫在读端前面。独立宿主把日志单独放进帧（<c>J &lt;len&gt;</c>），
/// 由这里补回「日志是读端首块」的进程内语义，控件读循环只需面对一条连续字节流。
/// 日志已在宿主侧清洗（终端查询序列被剔除），实时帧原样透传。
/// </summary>
internal sealed class ReplayPrefixStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _prefix;
    private readonly byte[] _scratch = new byte[8192];
    private int _offset;

    public ReplayPrefixStream(string prefix, Stream inner)
    {
        _inner = inner;
        _prefix = prefix.Length == 0 ? [] : Encoding.UTF8.GetBytes(prefix);
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<int>(cancellationToken);
        try { return new ValueTask<int>(ReadCore(buffer.Span)); }
        catch (Exception ex) { return ValueTask.FromException<int>(ex); }
    }

    private int ReadCore(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        if (_offset < _prefix.Length)
        {
            var n = Math.Min(buffer.Length, _prefix.Length - _offset);
            _prefix.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }
        var take = Math.Min(_scratch.Length, buffer.Length);
        var read = _inner.Read(_scratch, 0, take);
        if (read > 0) _scratch.AsSpan(0, read).CopyTo(buffer);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>底层流与连接归会话所有，这里不释放。</summary>
    protected override void Dispose(bool disposing) => base.Dispose(disposing);
}
