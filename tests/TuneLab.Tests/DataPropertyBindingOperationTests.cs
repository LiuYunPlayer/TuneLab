using TuneLab.Foundation;
using TuneLab.GUI.Controllers;
using Xunit;

namespace TuneLab.Tests;

// 值控件绑定到数据属性时，一次编辑 = 第一次真正改值 → 提交。获得焦点（ValueWillChange）不算开始：
// 只聚焦不输入的文本框不能挡住别处的写入方，也不能留下空的撤销步骤。
public class DataPropertyBindingOperationTests
{
    sealed class Node : DataObject
    {
        public Node(IDataObject? parent = null) : base(parent) { }
    }

    // 最小控件：由测试手动发三种事件。
    sealed class FakeController : IDataValueController<int>
    {
        public IActionEvent ValueWillChange => mWillChange;
        public IActionEvent ValueChanged => mChanged;
        public IActionEvent ValueCommitted => mCommitted;
        public int Value { get; private set; }
        public void Display(int value) => Value = value;

        public void Focus() => mWillChange.Invoke();
        public void Type(int value) { Value = value; mChanged.Invoke(); }
        public void Blur() => mCommitted.Invoke();

        readonly ActionEvent mWillChange = new();
        readonly ActionEvent mChanged = new();
        readonly ActionEvent mCommitted = new();
    }

    static (DataDocument document, DataStruct<int> property, FakeController controller) NewBound()
    {
        var document = new DataDocument();
        var property = new DataStruct<int>();
        property.Attach(new Node(document));
        var controller = new FakeController();
        controller.BindDataProperty(property, new DisposableManager());
        return (document, property, controller);
    }

    [Fact]
    public void FocusWithoutTyping_IsNotAnOperation_AndLeavesNoUndoStep()
    {
        var (document, _, controller) = NewBound();

        controller.Focus();
        Assert.True(document.Pushable());

        controller.Blur();
        Assert.True(document.Pushable());
        Assert.False(document.Undoable());
    }

    [Fact]
    public void Typing_StartsAnOperation_UntilCommitted()
    {
        var (document, property, controller) = NewBound();

        controller.Focus();
        controller.Type(3);
        Assert.True(document.IsOperating);
        Assert.False(document.Pushable());

        controller.Type(4);
        controller.Blur();
        Assert.False(document.IsOperating);
        Assert.True(document.Pushable());
        Assert.Equal(4, property.Value);

        Assert.True(document.Undo());   // 整段编辑是一个撤销步骤
        Assert.Equal(0, property.Value);
        Assert.False(document.Undoable());
    }

    [Fact]
    public void TypingBackToTheOriginalValue_LeavesNoUndoStep()
    {
        var (document, property, controller) = NewBound();

        controller.Focus();
        controller.Type(7);
        controller.Type(0);   // 改回原值
        controller.Blur();

        Assert.Equal(0, property.Value);
        Assert.True(document.Pushable());
        Assert.False(document.Undoable());
    }
}
