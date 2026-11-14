using System.Collections.Generic;
using TuneLab.Extensions;
using TuneLab.SDK;
using Xunit;

namespace TuneLab.Tests;

// 插件读到的播放状态（IPlayback / 宿主实现 PlaybackState）的封条：快照时序（WillModify 读旧值、Modified 读新值）、
// 只在值真变了时通知、停止时跳转也通知、没有音频引擎时的默认值。源用假的取值函数代替音频引擎。
public class PlaybackStateTests
{
    bool mPlaying;
    double mTime;

    PlaybackState Create() => new(() => mPlaying, () => mTime);

    [Fact]
    public void InitialValues_ComeFromSource()
    {
        mPlaying = true;
        mTime = 3.5;
        var state = Create();
        Assert.True(state.IsPlaying.Value);
        Assert.Equal(3.5, state.Time.Value);
    }

    [Fact]
    public void Time_WillModifyReadsOld_ModifiedReadsNew()
    {
        var state = Create();
        var seen = new List<string>();
        state.Time.WillModify.Subscribe(() => seen.Add("will:" + state.Time.Value));
        state.Time.Modified.Subscribe(() => seen.Add("did:" + state.Time.Value));

        mTime = 1.25;
        state.Refresh();

        Assert.Equal(["will:0", "did:1.25"], seen);
    }

    [Fact]
    public void IsPlaying_WillModifyReadsOld_ModifiedReadsNew()
    {
        var state = Create();
        var seen = new List<string>();
        state.IsPlaying.WillModify.Subscribe(() => seen.Add("will:" + state.IsPlaying.Value));
        state.IsPlaying.Modified.Subscribe(() => seen.Add("did:" + state.IsPlaying.Value));

        mPlaying = true;
        state.Refresh();

        Assert.Equal(["will:False", "did:True"], seen);
    }

    [Fact]
    public void Refresh_NotifiesOnlyWhatChanged()
    {
        var state = Create();
        int time = 0, playing = 0;
        state.Time.Modified.Subscribe(() => time++);
        state.IsPlaying.Modified.Subscribe(() => playing++);

        state.Refresh();                // 都没变
        Assert.Equal((0, 0), (time, playing));

        mPlaying = true;                // 只开始播放
        state.Refresh();
        Assert.Equal((0, 1), (time, playing));

        mTime = 0.02;                   // 播放中推进
        state.Refresh();
        Assert.Equal((1, 1), (time, playing));
    }

    [Fact]
    public void SeekWhileStopped_Notifies()
    {
        var state = Create();
        int time = 0;
        state.Time.Modified.Subscribe(() => time++);

        mTime = 12;                     // 停止状态下跳转：引擎同样发 ProgressChanged → Refresh
        state.Refresh();

        Assert.Equal(1, time);
        Assert.False(state.IsPlaying.Value);
        Assert.Equal(12, state.Time.Value);
    }

    [Fact]
    public void ExposedProperties_AreReadOnly()
    {
        var state = Create();
        Assert.IsNotAssignableFrom<TuneLab.Foundation.INotifiableProperty<double>>(state.Time);
        Assert.IsNotAssignableFrom<TuneLab.Foundation.INotifiableProperty<bool>>(state.IsPlaying);
    }

    [Fact]
    public void WithoutAudioEngine_StoppedAtZero()
    {
        // 测试进程里没有宿主注入、也没有音频引擎在跑：插件读到的是停在 0 秒的播放状态。
        var playback = TuneLabContext.Global.Playback;
        Assert.False(playback.IsPlaying.Value);
        Assert.Equal(0, playback.Time.Value);
    }
}
