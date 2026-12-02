DesktopWinter
让雪落在 Windows 桌面上，也落在你正在用的窗口上。

A Windows desktop snow overlay. Snow piles up on window edges and tumbles down when you move them.

雪花会落在窗口顶边，逐渐堆出松散的表层和压实的雪基。拖开窗口时，积雪从原地脱落，可能撞上下方窗口并重新堆积。前景窗口会挡住后面的积雪，鼠标点击可以穿过雪层。
快速开始
1. 准备 Windows 10 或 11 x64 和 .NET Desktop Runtime 8（x64）。
2. 解压 DesktopWinter-v0.15.zip，打开 publish 文件夹，双击 DesktopWinter.exe。运行时保留同目录下的 DLL 和配置文件。
3. 右键任务栏通知区域里的 DesktopWinter 图标，切换雪量、调节积雪上限或清除积雪。
当前版本的雪层覆盖主屏幕。启动时优先使用 Direct3D 11，GPU 路径不可用时会切换到 WPF。也可以从 publish 文件夹中运行 DesktopWinter.exe --wpf 来手动使用 WPF。
托盘菜单
选项	行为
雪量	小雪、中雪、大雪、停雪。停雪后已有积雪仍可留在桌面上。
积雪最大高度	可选 8、12、18、26 或 36 个逻辑像素，默认 18。调高后，新雪可以继续堆高。调低时，超出上限的积雪会脱落。
帧率	自动模式在电池供电时使用 30 FPS，接电时使用 60 FPS。也可以手动选择帧率。
全屏自动暂停	默认开启。主屏进入全屏时会暂停模拟并隐藏雪层，退出全屏后自动恢复。手动暂停优先。
小雪或停雪时缓慢消融	默认关闭。开启后表面的松雪先消退，压实的雪基保留得更久。
拖窗帧间隔	显示最近一次拖窗的 P95 和最长帧间隔。统计取自 GPU 提交或 WPF 绘制时间。


Ctrl + Alt + F12 可以手动暂停或恢复。快捷键被占用时，可以使用托盘菜单里的「暂停或恢复」。
技术栈
技术	用途
C# / .NET 8	使用固定时间步推进粒子，处理风场、碰撞、压实、滑落和消融。
C++17 / Direct3D 11 / DXGI / HLSL	使用实例化绘制批量渲染雪花与积雪。
DirectComposition	将带透明度的雪层合成到桌面。
Win32 / DWM	获取窗口边界及前后顺序，接收窗口移动事件，并处理全屏检测和鼠标穿透。
WPF / Windows Forms	WPF 提供备用渲染路径，Windows Forms 提供系统托盘菜单。


窗口移动时，程序只读取发生变化的窗口位置。积雪形状按窗口缓存，碰撞和遮挡查询借助空间索引缩小检查范围。
从源码构建
在 Windows x64 上安装 .NET 8 SDK 和 Visual Studio 或 Visual Studio Build Tools，并在安装器中选中「使用 C++ 的桌面开发」及 Windows SDK。

在项目根目录运行：
.\Build.bat
脚本会编译 SnowGpu.dll，并将自包含的 Windows x64 版本输出到 publish。

单独运行 WPF 后备路径可以用以下命令。这个入口只需要 .NET 8 SDK。
.\Run-WPF.bat
源码入口
- [`src/Simulation.cs`](src/Simulation.cs) · 粒子、积雪与遮挡计算
- [`src/Native.cs`](src/Native.cs) · Windows API 与窗口事件
- [`src/Program.cs`](src/Program.cs) · 应用入口、托盘交互与帧调度
- [`src/SnowView.cs`](src/SnowView.cs) · WPF 渲染
- [`src/GpuRenderer.cs`](src/GpuRenderer.cs) 和 [`native/SnowGpu.cpp`](native/SnowGpu.cpp) · 托管接口与原生 GPU 渲染
