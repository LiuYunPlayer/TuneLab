using TuneLab.Foundation;
using Xunit;

namespace TuneLab.Tests;

// 撤销根上的"进行中的操作"：与未提交命令分开记，任一存在即不可发起新的提交、不可撤销 / 重做。
// 操作与数据无关——按下还没移动、菜单开着时一条命令都没压，Pushable 也必须为 false。
public class DataDocumentOperationTests
{
    sealed class Node : DataObject
    {
        public Node(IDataObject? parent = null) : base(parent) { }
    }

    static (DataDocument document, DataStruct<int> leaf) NewDocument()
    {
        var document = new DataDocument();
        var leaf = new DataStruct<int>();
        leaf.Attach(new Node(document));
        return (document, leaf);
    }

    [Fact]
    public void Operation_WithoutAnyCommand_MakesDocumentNotPushable()
    {
        var (document, leaf) = NewDocument();
        Assert.True(document.Pushable());

        var token = leaf.BeginOperation();   // 从叶子登记，委托到撤销根
        Assert.True(document.IsOperating);
        Assert.False(document.Pushable());
        Assert.False(leaf.Pushable());

        token.Dispose();
        Assert.False(document.IsOperating);
        Assert.True(document.Pushable());
    }

    [Fact]
    public void Operations_Nest_AndOnlyTheLastEndClearsTheState()
    {
        var (document, leaf) = NewDocument();
        var outer = leaf.BeginOperation();
        var inner = document.BeginOperation();

        outer.Dispose();
        Assert.True(document.IsOperating);

        inner.Dispose();
        Assert.False(document.IsOperating);
    }

    [Fact]
    public void Token_IsIdempotent()
    {
        var (document, leaf) = NewDocument();
        var first = leaf.BeginOperation();
        var second = leaf.BeginOperation();

        first.Dispose();
        first.Dispose();   // 重复结束不能把别人的操作也结束掉
        Assert.True(document.IsOperating);

        second.Dispose();
        Assert.False(document.IsOperating);
    }

    [Fact]
    public void Operation_BlocksUndoAndRedo()
    {
        var (document, leaf) = NewDocument();
        leaf.Set(1);
        document.Commit();
        leaf.Set(2);
        document.Commit();
        document.Undo();
        Assert.True(document.Undoable());
        Assert.True(document.Redoable());

        using (leaf.BeginOperation())
        {
            Assert.False(document.Undoable());
            Assert.False(document.Redoable());
        }

        Assert.True(document.Undoable());
        Assert.True(document.Redoable());
    }

    [Fact]
    public void OperationEnded_FiresOnceWhenTheLastOperationEnds()
    {
        var (document, leaf) = NewDocument();
        int ended = 0;
        document.OperationEnded += () => ended++;

        var a = leaf.BeginOperation();
        var b = leaf.BeginOperation();
        a.Dispose();
        Assert.Equal(0, ended);
        b.Dispose();
        Assert.Equal(1, ended);
    }

    [Fact]
    public void OperationEnded_WaitsUntilUncommittedCommandsSettle()
    {
        var (document, leaf) = NewDocument();
        int ended = 0;
        bool pushableInCallback = false;
        document.OperationEnded += () => { ended++; pushableInCallback = document.Pushable(); };

        var token = leaf.BeginOperation();
        leaf.Set(1);
        token.Dispose();          // 视图常先回到空闲、再提交：此时还有未提交命令
        Assert.Equal(0, ended);

        document.Commit();
        Assert.Equal(1, ended);
        Assert.True(pushableInCallback);
    }

    [Fact]
    public void OperationEnded_AfterDiscard()
    {
        var (document, leaf) = NewDocument();
        int ended = 0;
        document.OperationEnded += () => ended++;

        var token = leaf.BeginOperation();
        leaf.Set(1);
        token.Dispose();
        document.Discard();
        Assert.Equal(1, ended);
    }

    [Fact]
    public void OperationEnded_FiresOnceWhenANewOperationStartsBeforeSettling()
    {
        var (document, leaf) = NewDocument();
        int ended = 0;
        document.OperationEnded += () => ended++;

        var first = leaf.BeginOperation();
        leaf.Set(1);
        first.Dispose();
        var second = leaf.BeginOperation();   // 未落定就接上了新的操作
        document.Commit();
        Assert.Equal(0, ended);
        second.Dispose();
        Assert.Equal(1, ended);
    }

    [Fact]
    public void StatusChanged_FiresOnEnteringAndLeaving()
    {
        var (document, leaf) = NewDocument();
        int changes = 0;
        document.StatusChanged += () => changes++;

        var a = leaf.BeginOperation();
        var b = leaf.BeginOperation();   // 已在操作中：不再发
        Assert.Equal(1, changes);
        a.Dispose();
        Assert.Equal(1, changes);
        b.Dispose();
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Token_EndsOnTheDocumentItBeganOn_EvenAfterReparent()
    {
        var (document, leaf) = NewDocument();
        var token = leaf.BeginOperation();

        var other = new DataDocument();
        leaf.Attach(other);
        Assert.False(other.IsOperating);

        token.Dispose();
        Assert.False(document.IsOperating);
        Assert.False(other.IsOperating);
    }

    [Fact]
    public void DetachedObject_GetsAnEmptyToken()
    {
        var leaf = new DataStruct<int>();
        var token = leaf.BeginOperation();
        Assert.Same(NoOperation.Instance, token);
        Assert.True(leaf.Pushable());
        token.Dispose();
    }

    [Fact]
    public void UncommittedCommands_StillBlockPushable_WithoutAnyOperation()
    {
        var (document, leaf) = NewDocument();
        leaf.Set(5);
        Assert.False(document.IsOperating);
        Assert.False(document.Pushable());
        document.Commit();
        Assert.True(document.Pushable());
    }
}
