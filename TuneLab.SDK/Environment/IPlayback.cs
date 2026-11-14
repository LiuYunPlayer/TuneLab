using TuneLab.Foundation;

namespace TuneLab.SDK;

// 播放状态（宿主实现，插件勿实现）：播没播、播到哪。只读——播放 / 暂停 / 跳转这些控制不在这里（归动作面的 transport.*）。
// 经 TuneLabContext.Global.Playback 取得，全局一份、随宿主同生共死。
//
// · 两个属性都在 UI 线程（与画布回调同一个线程）通知。宿主维护快照：WillModify 里读到旧值、Modified 里读到新值。
// · 不限频：播放中每个音频缓冲推进一次 Time，约每秒几十次，随缓冲大小与采样率变化，频率不做保证。处理要轻（记一下、
//   请求重画），要更低的频率自己限；别拿两次通知的间隔计时，要时间就读 Time。
// · 停止时 Time 只在跳转（用户点时间轴、跳到起点……）时变。
// · 没有打开工程、或宿主没有音频引擎时（如命令行）Time 为 0、IsPlaying 为 false，且永不通知。
public interface IPlayback
{
    // 是否正在播放。
    IReadOnlyNotifiableProperty<bool> IsPlaying { get; }

    // 播放头位置：全局秒（工程起点为 0），与合成侧音符时间、自动化轨求值同一口径。
    IReadOnlyNotifiableProperty<double> Time { get; }
}
