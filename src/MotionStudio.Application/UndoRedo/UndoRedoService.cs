using MotionStudio.Core;

namespace MotionStudio.Application.UndoRedo;

public sealed class UndoRedoService : IUndoRedoService
{
    public const int DefaultMaxHistoryDepth = 300;
    private static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(600);

    private readonly LinkedList<IUndoableCommand> _undoHistory = new();
    private readonly Stack<IUndoableCommand> _redoStack = new();
    private readonly int _maxHistoryDepth;

    public UndoRedoService(int maxHistoryDepth = DefaultMaxHistoryDepth)
    {
        _maxHistoryDepth = Math.Max(16, maxHistoryDepth);
    }

    public bool CanUndo => _undoHistory.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoHistory.Count;
    public int RedoCount => _redoStack.Count;
    public string? NextUndoDescription => _undoHistory.Last?.Value.Description;
    public string? NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : null;

    public event EventHandler? HistoryChanged;

    public void Execute(IUndoableCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        command.Execute();
        _redoStack.Clear();

        if (command is IMergeableUndoableCommand incoming &&
            _undoHistory.Last?.Value is IMergeableUndoableCommand top &&
            string.Equals(top.MergeKey, incoming.MergeKey, StringComparison.Ordinal) &&
            (incoming.TimestampUtc - top.TimestampUtc) <= MergeWindow &&
            top.TryMerge(incoming))
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        PushUndoBounded(command);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Undo()
    {
        if (_undoHistory.Last is null)
        {
            return false;
        }

        var command = _undoHistory.Last.Value;
        _undoHistory.RemoveLast();
        command.Undo();
        _redoStack.Push(command);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
        {
            return false;
        }

        var command = _redoStack.Pop();
        command.Execute();
        PushUndoBounded(command);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Clear()
    {
        if (_undoHistory.Count == 0 && _redoStack.Count == 0)
        {
            return;
        }

        _undoHistory.Clear();
        _redoStack.Clear();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PushUndoBounded(IUndoableCommand command)
    {
        _undoHistory.AddLast(command);
        while (_undoHistory.Count > _maxHistoryDepth)
        {
            _undoHistory.RemoveFirst();
        }
    }
}
