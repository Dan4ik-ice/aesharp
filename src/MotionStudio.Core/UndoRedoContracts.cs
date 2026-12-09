namespace MotionStudio.Core;

public interface IUndoableCommand
{
    string Description { get; }
    void Execute();
    void Undo();
}

/// <summary>
/// Optional interface for commands that can coalesce rapid consecutive edits
/// (such as slider drags or spinner ticks) into a single undo entry.
/// </summary>
public interface IMergeableUndoableCommand : IUndoableCommand
{
    string MergeKey { get; }
    DateTimeOffset TimestampUtc { get; }
    bool TryMerge(IMergeableUndoableCommand next);
}

public interface IUndoRedoService
{
    bool CanUndo { get; }
    bool CanRedo { get; }
    int UndoCount { get; }
    int RedoCount { get; }
    string? NextUndoDescription { get; }
    string? NextRedoDescription { get; }

    event EventHandler? HistoryChanged;

    void Execute(IUndoableCommand command);
    bool Undo();
    bool Redo();
    void Clear();
}
