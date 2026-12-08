using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TuneLab.Foundation;

namespace TuneLab.Foundation;

public class DataDocument : DataObject
{
    public event Action? StatusChanged;
    // 有没有未提交的改动。StatusChanged 在每压进一条命令时也会发；要只认"落定"（提交 / 放弃 / 撤销 / 重做之后）的，
    // 在回调里看它为 false 即可——编辑进行中（含拖动的 DiscardTo + 重放）它一直为 true。
    public bool HasUncommittedChanges => mUncommitedCommands.Count > 0;
    public override bool HasUncommittedCommands() => HasUncommittedChanges;
    public override Head Head => new(mCommitedCommands.Count + mUncommitedCommands.Count);
    
    public DataDocument() { }

    public void Clear()
    {
        mCommitedCommands.Clear();
        mRedoCommands.Clear();
        mUncommitedCommands.Clear();

        StatusChanged?.Invoke();
        NotifyIfSettled();
    }

    // 能否安全发起一段新的提交：没有未提交命令，且没有进行中的操作。两件事分开记：未提交命令说的是"数据有在途改动"，
    // 进行中的操作说的是"用户正在改东西"——按下鼠标还没移动、菜单开着、文本框改了还没提交时数据可能一点没动。
    public override bool Pushable()
    {
        return mUncommitedCommands.IsEmpty() && !IsOperating;
    }

    // —— 进行中的操作（见 IDataObject.BeginOperation）——
    // 计数、可嵌套；多余的结束什么都不做（记一条错误，句柄本身幂等，只会因外部误用发生）。
    // 进入 / 全部结束时各发一次 StatusChanged（撤销菜单等据此刷新可用性）。
    // OperationEnded = 操作全部结束、且数据已落定（没有未提交命令，即 Pushable 恢复）时发一次，供等操作结束再做事的一方
    //（拒绝后重试的写入方等）挂上：回调里读到的是落定后的文档。操作结束时若还有未提交命令（视图常先回到空闲状态、
    // 再提交或丢弃），推迟到它们被提交 / 丢弃之后再发；期间又开始了新的操作，则改由那次操作结束时发。
    public bool IsOperating => mOperations > 0;
    public event Action? OperationEnded;

    public override IDisposable BeginOperation()
    {
        mEndedPending = false;   // 新的操作接上了：由它结束时再发
        if (mOperations++ == 0)
            StatusChanged?.Invoke();
        return new OperationToken(this);
    }

    void EndOperation()
    {
        if (mOperations == 0)
        {
            Log.Error("DataDocument: an operation ended more times than it began.");
            return;
        }

        if (--mOperations > 0)
            return;

        // 先记下待发、再发 StatusChanged：回调里同步接上新的操作会清掉它（由新操作结束时发），不会在这里再补一次。
        mEndedPending = true;
        StatusChanged?.Invoke();
        NotifyIfSettled();
    }

    void NotifyIfSettled()
    {
        if (!mEndedPending || IsOperating || !mUncommitedCommands.IsEmpty())
            return;
        mEndedPending = false;
        OperationEnded?.Invoke();
    }

    sealed class OperationToken(DataDocument document) : IDisposable
    {
        public void Dispose()
        {
            if (mDisposed)
                return;
            mDisposed = true;
            document.EndOperation();
        }

        bool mDisposed;
    }

    public bool Undoable()
    {
        if (!mUncommitedCommands.IsEmpty() || IsOperating)
            return false;

        if (mCommitedCommands.IsEmpty())
            return false;

        return true;
    }

    public bool Redoable()
    {
        if (!mUncommitedCommands.IsEmpty() || IsOperating)
            return false;

        if (mRedoCommands.IsEmpty())
            return false;

        return true;
    }

    public override bool Commit()
    {
        if (mUncommitedCommands.IsEmpty())
            return false;

        mCommitedCommands.Push(new CompositeCommand(mUncommitedCommands));
        mUncommitedCommands.Clear();
        mRedoCommands.Clear();
        StatusChanged?.Invoke();
        NotifyIfSettled();

        return true;
    }

    public override bool Discard()
    {
        if (mUncommitedCommands.IsEmpty())
            return false;

        for (int i = mUncommitedCommands.Count - 1; i >= 0; i--)
        {
            mUncommitedCommands[i].Undo();
        }
        mUncommitedCommands.Clear();
        StatusChanged?.Invoke();
        NotifyIfSettled();

        return true;
    }

    public override bool DiscardTo(Head head)
    {
        if (Head == head)
            return false;

        // TODO: 优化，预先检查未提交的改动中是否包含传入的head
        while (!mUncommitedCommands.IsEmpty())
        {
            mUncommitedCommands.ConstLast().Undo();
            mUncommitedCommands.RemoveAt(mUncommitedCommands.Count - 1);
            if (Head == head)
                break;
        }
        NotifyIfSettled();

        return true;
    }

    public override bool Undo()
    {
        if (!Undoable())
            return false;

        var command = mCommitedCommands.Pop();
        command.Undo();
        mRedoCommands.Push(command);
        StatusChanged?.Invoke();

        return true;
    }

    public override bool Redo()
    {
        if (!Redoable())
            return false;

        var command = mRedoCommands.Pop();
        command.Redo();
        mCommitedCommands.Push(command);
        StatusChanged?.Invoke();

        return true;
    }

    protected override void Push(IDataCommand command)
    {
        mUncommitedCommands.Add(command);
        StatusChanged?.Invoke();
    }

    readonly Stack<IDataCommand> mCommitedCommands = new();
    readonly Stack<IDataCommand> mRedoCommands = new();
    readonly List<IDataCommand> mUncommitedCommands = new();
    int mOperations;
    bool mEndedPending;   // 操作已全部结束、等未提交命令落定后再发 OperationEnded
}
