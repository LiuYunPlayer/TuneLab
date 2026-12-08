using TuneLab.Input;
using Xunit;

namespace TuneLab.Tests;

// 动作的全局闸门：用户操作进行中，命令面与键盘分发（ExecuteUnlessOperating）不跑改工程的动作；
// 菜单项点击走 Execute、不过闸门（右键菜单开着本身就算一次操作，过闸门会拦掉用户自己点的那一项）。
[Collection("ActionRegistry")]   // ActionRegistry 是进程级静态表
public class ActionOperationGateTests : System.IDisposable
{
    const string Reason = "busy for the test";
    readonly System.Func<string?>? mSavedGate = ActionRegistry.ProjectEditBlocked;

    public void Dispose() => ActionRegistry.ProjectEditBlocked = mSavedGate;

    sealed class Probe : System.IDisposable
    {
        public int Ran;
        readonly string mId;

        public Probe(string id, ActionKind kind)
        {
            mId = id;
            ActionRegistry.Register(new()
            {
                Id = id,
                DisplayName = () => "Probe " + id,
                Kind = kind,
                Execute = () => Ran++,
            });
        }

        public void Dispose() => ActionRegistry.Unregister(mId);
    }

    [Fact]
    public void ProjectEdit_IsBlockedWhileOperating()
    {
        using var probe = new Probe("test.gate.edit", ActionKind.ProjectEdit);
        ActionRegistry.ProjectEditBlocked = () => Reason;

        Assert.Equal(Reason, ActionRegistry.ExecuteUnlessOperating("test.gate.edit"));
        Assert.Equal(0, probe.Ran);
    }

    [Fact]
    public void ProjectEdit_RunsWhenNotOperating()
    {
        using var probe = new Probe("test.gate.edit2", ActionKind.ProjectEdit);
        ActionRegistry.ProjectEditBlocked = () => null;

        Assert.Null(ActionRegistry.ExecuteUnlessOperating("test.gate.edit2"));
        Assert.Equal(1, probe.Ran);
    }

    [Fact]
    public void AppState_IsNotGated()
    {
        using var probe = new Probe("test.gate.app", ActionKind.AppState);
        ActionRegistry.ProjectEditBlocked = () => Reason;

        Assert.Null(ActionRegistry.ExecuteUnlessOperating("test.gate.app"));
        Assert.Equal(1, probe.Ran);
    }

    [Fact]
    public void PlainExecute_IsNotGated_ForMenuClicks()
    {
        using var probe = new Probe("test.gate.menu", ActionKind.ProjectEdit);
        ActionRegistry.ProjectEditBlocked = () => Reason;

        Assert.Null(ActionRegistry.Execute("test.gate.menu"));
        Assert.Equal(1, probe.Ran);
    }
}
