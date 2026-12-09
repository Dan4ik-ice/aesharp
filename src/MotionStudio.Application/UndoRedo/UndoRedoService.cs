using MotionStudio.Core;

namespace MotionStudio.Application.UndoRedo;

public sealed class UndoRedoService : IUndoRedoService
{
    private static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(600);

    private readonly Stack<IUndoableCommand> _undoStack = new();
    private readonly Stack<IUndoableCommand> _redoStack = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;
    public string? NextUndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Description : null;
    public string? NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : null;

    public event EventHandler? HistoryChanged;

    public void Execute(IUndoableCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        command.Execute();
        _redoStack.Clear();

        if (command is IMergeableUndoableCommand incoming &&
            _undoStack.Count > 0 &&
            _undoStack.Peek() is IMergeableUndoableCommand top &&
            string.Equals(top.MergeKey, incoming.MergeKey, StringComparison.Ordinal) &&
            (incoming.TimestampUtc - top.TimestampUtc) <= MergeWindow &&
            top.TryMerge(incoming))
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _undoStack.Push(command);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0)
        {
            return false;
        }

        var command = _undoStack.Pop();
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
        _undoStack.Push(command);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Clear()
    {
        if (_undoStack.Count == 0 && _redoStack.Count == 0)
        {
            return;
        }

        _undoStack.Clear();
        _redoStack.Clear();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }
}
