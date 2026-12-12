namespace Fiberish.Core.VFS.TTY;

/// <summary>Guest-visible line discipline state. Host input must be quiesced during capture.</summary>
public sealed class TtyCheckpoint
{
    public uint InputFlags { get; set; }
    public uint OutputFlags { get; set; }
    public uint ControlFlags { get; set; }
    public uint LocalFlags { get; set; }
    public byte[] ControlCharacters { get; set; } = [];
    public ushort Rows { get; set; }
    public ushort Columns { get; set; }
    public int ForegroundPgrp { get; set; }
    public int SessionId { get; set; }
    public bool LiteralNext { get; set; }
    public bool OutputStopped { get; set; }
    public bool InputClosed { get; set; }
}

public partial class TtyDiscipline
{
    internal TtyCheckpoint CaptureCheckpoint()
    {
        if (HasPendingInput || Device.HasBufferedInput || Volatile.Read(ref _inputDispatchPending) != 0)
            throw new NotSupportedException("Buffered terminal input is not supported in checkpoints.");
        lock (_lock)
        {
            if (_canonBuffer.Count != 0 || _pendingBlockingReadCounts.Count != 0 || _pendingReadTimeouts.Count != 0)
                throw new NotSupportedException("Terminal input or a terminal read is pending.");
            return new TtyCheckpoint { InputFlags = _iflag, OutputFlags = _oflag, ControlFlags = _cflag,
                LocalFlags = _lflag, ControlCharacters = [.. _cc], Rows = _rows, Columns = _cols,
                ForegroundPgrp = ForegroundPgrp, SessionId = SessionId, LiteralNext = _lnextPending,
                OutputStopped = _outputStopped, InputClosed = _inq.CaptureCheckpointClosed() };
        }
    }

    internal void RestoreCheckpoint(TtyCheckpoint state)
    {
        if (state.ControlCharacters?.Length != _cc.Length)
            throw new InvalidDataException("Invalid terminal checkpoint.");
        if (HasPendingInput || Device.HasBufferedInput || Volatile.Read(ref _inputDispatchPending) != 0)
            throw new InvalidOperationException("Restore requires an empty terminal input queue.");
        _inq.CaptureCheckpointClosed();
        lock (_lock)
        {
            if (_canonBuffer.Count != 0 || _pendingBlockingReadCounts.Count != 0 || _pendingReadTimeouts.Count != 0)
                throw new InvalidOperationException("Restore requires an idle terminal.");
            _iflag = state.InputFlags; _oflag = state.OutputFlags; _cflag = state.ControlFlags; _lflag = state.LocalFlags;
            state.ControlCharacters.CopyTo(_cc, 0); _rows = state.Rows; _cols = state.Columns;
            ForegroundPgrp = state.ForegroundPgrp; SessionId = state.SessionId; _lnextPending = state.LiteralNext;
            _outputStopped = state.OutputStopped;
            _inq.RestoreCheckpointClosed(state.InputClosed);
        }
    }
}
