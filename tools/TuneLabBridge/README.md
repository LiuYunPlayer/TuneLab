# TuneLab DAW Bridge for macOS

可选的 VST3 乐器。每个实例向宿主输出一条 TuneLab 合成轨的立体声音频。宿主控制时间轴，TuneLab 负责调声和合成。使用时无需打开命令桥。

## 从源码构建

需要 macOS、Xcode 命令行工具、.NET 8、CMake 3.22 以上、Ninja 和单独准备的 JUCE 8 源码。开发环境为 Apple Silicon 和 JUCE 8.0.8。仓库不附带 JUCE 或插件二进制。请按所使用的 JUCE 版本查阅其许可。

在仓库根目录执行以下命令，将 JUCE_SOURCE_DIR 改为实际路径。

```sh
dotnet build TuneLab/TuneLab.csproj -c Debug
cmake -S tools/TuneLabBridge -B /tmp/tl-bridge -G Ninja \
  -DCMAKE_BUILD_TYPE=Debug -DJUCE_SOURCE_DIR=/path/to/JUCE
cmake --build /tmp/tl-bridge --target TuneLabBridge_VST3 BridgeTests
ctest --test-dir /tmp/tl-bridge --output-on-failure
dotnet test tests/TuneLab.Tests/TuneLab.Tests.csproj --filter 'FullyQualifiedName~DawLinkTests|FullyQualifiedName~MonitoringTests'
```

将 `/tmp/tl-bridge/TuneLabBridge_artefacts/Debug/VST3/TuneLab DAW Bridge.vst3` 复制到 `~/Library/Audio/Plug-Ins/VST3/`，让宿主重新扫描。使用同一份源码构建的 TuneLab 打开工作副本。常规 .NET 构建不会安装或编译插件。

## 建立连接

1. 在宿主新建乐器轨，加载 **TuneLab DAW Bridge**。点 **Import .tlpx**，选择可信的本机工程。用 TuneLab 打开 Finder 显示的工作副本。导入不会修改原文件。
2. 选择 **Track 1** 至 **Track 16**。编号按 TuneLab 当前轨道顺序计算，包含空轨和音频轨，重排后应核对编号。只回传有已合成音符的 MIDI 片段，考虑轨道音量、声像、静音和独奏。音频片段不回传。
3. 需要多路输出时，在同一宿主进程内复制已配置的乐器及其插件状态，再让各实例选择不同编号。检查各实例显示相同会话编号。再次导入文件会新建独立会话。
4. **DAW** 模式下宿主出声，编辑器跟随播放位置并关闭本机监听。要单独试听，先停宿主，再点 TuneLab 工具栏的 **DAW** 切到 **Local**。点 **Local** 恢复跟随。普通工程不显示这个按钮。
5. 改完后等模式旁的 **…** 消失，确认所需的插件实例显示 **Audio cached**，再保存宿主工程或开始离线导出。**…** 代表快照或合成缓存尚未就绪。若持续等待，请检查声库和合成状态。**!** 代表同步异常，请查看日志。

## 保存与恢复

宿主获取插件状态时，每个实例都会嵌入最新已发布的原生工程快照、会话编号、轨道编号及校验值。刚编辑完立即保存可能只拿到上一份快照。宿主必须支持保存插件状态。插件不解析宿主工程格式，也不会自动启动编辑器。

重开时，若本机缓存的完成标记和快照与内嵌工程一致，可直接使用已合成音频。需要编辑或重新合成时点 **Show in Finder**，用 TuneLab 打开显示的副本。若缓存不匹配，会保留原目录并为恢复的版本另建副本。工程引用的声库、外部资源和扩展需要另行准备，移动工程后可能要重新链接相对路径。

每个会话在 `~/Library/Application Support/TuneLab/DawSessions/` 下有单独目录，含工作副本、快照、时钟和分轨缓存。关闭宿主和编辑器、确认最新工程已另存或已嵌入后，才可移除不用的会话目录。删除后下次需要重新合成。

## 运行边界

- 插件按宿主的绝对时间读音频。让两个工程的起点和速度图匹配。宿主停止处理插件时无法传递定位，插件也不反向控制宿主走带。
- 编辑器约每 20 ms 读取一次时钟，提交编辑后约每 150 ms 检查一次快照。后台线程加载已发布的分轨，音频回调不等待文件读写。正在合成的轨道可能暂时无声。请等全部需要的轨道就绪再开始导出。
- 每个实例的工程数据上限为 32 MiB，每条立体声缓存上限为 512 MiB。缓存按片段存储，用线性插值适配宿主采样率。长工程和多实例会增加内存与磁盘占用。
- 目前仅支持 macOS 和同一用户的本机工作目录。尚未验证分进程托管插件、多台主机同时使用一个会话或商业宿主的自动休眠行为。
