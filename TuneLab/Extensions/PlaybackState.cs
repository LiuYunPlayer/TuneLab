using System;
using TuneLab.Audio;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.Extensions;

// IPlayback 的宿主实现：音频引擎播放状态的快照。引擎的值由音频线程推进，插件不能直接读它（读到的会和通知对不上），
// 所以在 UI 线程上维护一份快照，只在引擎的两个事件里刷新：PlayStateChanged（播放 / 暂停，含播到末尾自动停）与
// ProgressChanged（播放中每个缓冲一次 + 任何时候的跳转）。两个事件都在 UI 线程上发。
// 刷新时逐个属性比较、变了才通知（NotifiableProperty 保证 WillModify 读旧值、Modified 读新值）。
internal sealed class PlaybackState : IPlayback
{
    public IReadOnlyNotifiableProperty<bool> IsPlaying => mIsPlaying;
    public IReadOnlyNotifiableProperty<double> Time => mTime;

    // 接到音频引擎上（全局一份，随进程存活，不退订）。
    public static PlaybackState FromAudioEngine()
    {
        var state = new PlaybackState(() => AudioEngine.IsPlaying, () => AudioEngine.CurrentTime);
        AudioEngine.PlayStateChanged += state.Refresh;
        AudioEngine.ProgressChanged += state.Refresh;
        return state;
    }

    public PlaybackState(Func<bool> isPlaying, Func<double> time)
    {
        mReadIsPlaying = isPlaying;
        mReadTime = time;
        mIsPlaying = new(isPlaying());
        mTime = new(time());
    }

    // 从源重新取值。
    public void Refresh()
    {
        mIsPlaying.Set(mReadIsPlaying());
        mTime.Set(mReadTime());
    }

    // 只读包装：插件拿到的对象转不成可写属性。
    sealed class Snapshot<T>(T initial) : IReadOnlyNotifiableProperty<T> where T : notnull
    {
        public T Value => mValue.Value;
        public IActionEvent WillModify => mValue.WillModify;
        public IActionEvent Modified => mValue.Modified;
        public void Set(T value) => mValue.Value = value;

        readonly NotifiableProperty<T> mValue = new(initial);
    }

    readonly Func<bool> mReadIsPlaying;
    readonly Func<double> mReadTime;
    readonly Snapshot<bool> mIsPlaying;
    readonly Snapshot<double> mTime;
}
