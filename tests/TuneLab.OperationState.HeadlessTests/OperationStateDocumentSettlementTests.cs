using TuneLab.Foundation;
using Xunit;

namespace TuneLab.Tests;

public class OperationStateDocumentSettlementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredEndFiresOnlyWhenThePendingHistoryIsFullyCleared(bool clearHistory)
    {
        var document = new DataDocument();
        var field = new DataStruct<int>(document);
        field.Set(1);
        Assert.True(document.Commit());
        field.Set(2);
        Assert.True(document.Commit());
        Assert.True(document.Undo());
        var settledHead = document.Head;
        Head intermediateHead;
        var notifications = new List<(bool Pushable, int Value)>();
        document.OperationEnded += () => notifications.Add((document.Pushable(), field.Value));
        using (document.BeginOperation())
        {
            field.Set(3);
            intermediateHead = document.Head;
            field.Set(4);
        }
        Assert.Empty(notifications);
        Assert.False(document.Undo());
        Assert.False(document.Redo());
        Assert.Empty(notifications);

        if (clearHistory)
        {
            document.Clear();
            Assert.Equal((true, 4), Assert.Single(notifications));
            Assert.False(document.Undo());
            Assert.False(document.Redo());
        }
        else
        {
            Assert.True(document.DiscardTo(intermediateHead));
            Assert.Empty(notifications);
            Assert.False(document.Pushable());
            Assert.True(document.DiscardTo(settledHead));
            Assert.Equal((true, 1), Assert.Single(notifications));
            Assert.True(document.Redo());
            Assert.True(document.Undo());
        }
        Assert.Single(notifications);
    }

    [Fact]
    public void StatusChangedCanHandOffToAnotherOperationWithoutDuplicateNotification()
    {
        var document = new DataDocument();
        var first = document.BeginOperation();
        var field = new DataStruct<int>(document);
        field.Set(1);
        bool handedOff = false;
        int ended = 0;
        document.OperationEnded += () => ended++;
        document.StatusChanged += () =>
        {
            if (document.IsOperating || handedOff)
                return;
            Assert.True(document.HasUncommittedCommands());
            handedOff = true;
            using var second = document.BeginOperation();
            Assert.True(document.Commit());
        };

        first.Dispose();
        Assert.True(handedOff);
        Assert.True(document.Pushable());
        Assert.Equal(1, ended);
    }
}
