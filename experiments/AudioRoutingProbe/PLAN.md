# 音频路由最小验证（未安装/未播放）

目标：沿用已验收的Windows实时字幕识别，验证“自有目标播放器 → ProcTap按进程捕获 → 虚拟播放设备 → Windows字幕 → StudySub翻译”。

## 已准备

- 开发恢复点：docs/RECOVERY_POINT_LATEST.json；从docs/RESUME_AUDIO_ROUTING.md续接。
- 官方VB-CABLE Pack45下载到build/audio-routing，ZIP SHA256 b950e39f01af1d04ea623c8f6d8eb9b6ea5c477c637295fabf20631c85116bfb。
- x64安装器、驱动及CAT签名Valid；signtool /kp /c目录验证通过，CAT签名者Microsoft Windows Hardware Compatibility Publisher。
- INF版本3.3.1.7（2024-10-07），硬件ID VBAudioVACWDM。当前未检测到已存在的相应MEDIA设备。
- 安装前播放端点及Console/Multimedia/Communications三个默认播放角色已保存：build/audio-routing/before-driver-endpoints.json。

## 精确实验拓扑

1. 原物理输出P：Senary Audio（具体ID使用快照，不能仅按名称猜测）。
2. 新虚拟播放端点V：CABLE Input，重启后确认设备状态正常并记录精确ID。
3. 仅在实际字幕验证前，临时把Windows默认播放输出切到V；Windows实时字幕监听V。届时先提醒用户，并在测试后恢复所有角色。
4. 两个自有固定合成英语播放器都显式输出P（Senary Audio）。目标句含neural network/derivative；干扰句含purple elephants/secret marker。
5. ProcTap只捕获自有目标播放器PID，把48kHz立体声PCM副本送入V。原播放器继续向P播放，用户仍从扬声器听到目标音频；干扰只在P上播放，不应进入Windows字幕。不开实体麦克风。
6. 在全新独立StudySub测试data中检查目标句及译文；干扰标记不能出现。播放成功不是字幕识别成功。
7. 停止采集/播放器/字幕测试；精确恢复之前每个默认播放角色；再次枚举核对。

核心设计是“复制音频”：目标应用原声留在扬声器，Process Loopback只读取该应用的混音副本并推送到CABLE，系统字幕从CABLE识别。不要把用户日常系统输出或目标应用直接改送CABLE，否则确实可能听不到原声。当前只是独立合成播放器原型，后续接普通课程应用还需验证进程捕获、默认设备切换影响、延迟和恢复。主程序不先加入来源按钮。

## 验收与停止条件

- Windows字幕在目标播放过程中持续产出目标识别，StudySub显示对应中文；干扰标记不进入本次合成历史。
- 用户原有听音不中断、目标不重复回放、停止后无后台读取、退出后默认角色全部恢复。
- 驱动/端点未就绪、不能保证精确恢复、输入设备身份不明，立即停止扩大实验。
- 这只是控制两个测试程序的链路证明；普通新启动应用可能跟随新的默认输出V，后续仍需验证应用端点路由、会话迁移和异常恢复。不能据此直接宣称任意应用隔离已交付。

## 安装与回滚（都需要用户明确许可）

运行已验签的VBCABLE_Setup_x64.exe需管理员确认。只用供应商交互安装方式，未采用未经官方文档确认的静默参数。
供应商要求安装/卸载后重启；不主动重启。若需重启，在此记录已安装状态，用户安排重启后续接。
卸载前先恢复原默认设备并关闭测试进程，再运行同一供应商安装器的Remove功能；不要按模糊名称批量删驱动。
新驱动首次安装后如默认设备自动变化，应和快照比对并恢复到原听音设备；正式测试临时切换另记录。

## 许可及迁移

VB-CABLE为donationware，可以先测试，非开源依赖。包内readme要求未经作者同意不得集成到另一安装流程；官网当前允许满足捐赠标识条件的分发，存在文案差异。
最小验证使用用户独立安装的官方原包，不捆绑进StudySub安装器。最终分享先采用“官方驱动前置安装”说明，避免擅自重打包。
其他电脑可能需先安装驱动、重启并配置，不能再声称完全解压即用。

来源：https://vb-audio.com/Cable/ 、https://vb-audio.com/Services/licensing.htm 、官方包readme.txt、https://support.microsoft.com/en-us/accessibility/windows/use-live-captions-to-better-understand-audio 。
