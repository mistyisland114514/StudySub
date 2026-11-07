# StudySub Windows 字幕客户端

Latest: 0.2.19 language guide + optional compatible API (0.2.18 boundary).
Run Translation.Tests for35 fake HTTP/DPAPI checks. Core.Tests now107 offline
checks,119 with STUDYSUB_JAPANESE_SYNTHETIC=1 (fixed text to free Google only).
Japanese Windows audio recognition remains manual; see docs/JAPANESE_ACCEPTANCE_2026-10-23.md.


当前可运行目录：`dist/StudySub-Captions-0.2.17-win-x64`，不需要每次打ZIP。

0.2.17在已有系统/应用来源上新增麦克风，选择设备并开始后采集，暂停释放、继续重连。
本机阵列真实拾取固定合成音频、字幕/翻译/五格式及故障恢复通过；34项针对性检查通过。
人声、噪声及其他设备仍需测试，单声道设备暂时明确拒绝。详见MICROPHONE_ACCEPTANCE文档。

0.2.16新增“指定应用”音源（需本机VB-CABLE）：保留物理默认播放，捕获所选进程树副本，
临时指定Windows字幕应用读取CABLE。专用Edge完整三句、三条中文、实时预览、五格式导出，
以及主程序/控制器终止恢复已实测通过。30项针对性检查通过；其他应用和跨电脑尚需验收。
详见`docs/ACCEPTANCE_APPLICATION_AUDIO_2026-10-23.md`。既有0.2.15字幕体验已由用户验收。

约3个识别词触发实时预览，最近两句最多64 token提供上下文；识别修订时保留
最后配对的双语字幕，等新结果到达后替换，减少清空闪烁。正式历史与导出独立。

英文默认在上、中文在下，齿轮可交换位置。两窗分别通过⚙→字号→输入字号
设置6–96的数字（支持小数），新设置默认均16，旧字号保留。无系统标题栏，
框内暂停/移动/设置；右下角手柄调整宽度。字幕换行自动增高，文字变少或空白
自动缩回最小操作条，关联下窗跟随收回；过长仍受屏高上限限制。
“测试悬浮窗”依次切换长、短、空白合成文字，不采集、不联网、不保存课程。

历史0.2.15的101项离线检查与发布/ZIP校验通过；双窗外观及伸缩体验已获用户验收。
0.2.16保留既有字幕界面，仅新增音源入口和独立捕获/恢复组件。

以下 0.2.7 说明和证据保留作历史：

0.2.7 按完整句翻译：句末标点及该句原文保持约 600 毫秒后提交，下一句持续增长
不会拖住上一句；取消固定三秒发送半句话。缩写句点和小数不会直接触发翻译，
临时句点被撤回时重新等待；无标点的末段在停止时补译。标点只是识别线索，
不能保证语义已完整，实际课程体验仍待用户验收。

74 项离线检查通过，包含一分钟无全局停顿的逐句提交测试。生产 Google
翻译器另有 3 项合成文本联网检查通过：完整英语句子在会话结束前获得中文，
持续更新的下一句未被提交；单次 HTTP 请求约 83 毫秒，仅为本次结果。
未采集真实课程或麦克风内容。发布构建无警告，独立解压后启动/布局/退出通过。
0.2.5 的识别、悬浮、历史与全部导出，以及本机换目录运行已获用户验收。
解压后双击 `StudySub.Captions.exe`；完整使用说明随包提供。

此客户端采用上游 LiveCaptions Translator 的 Windows 字幕读取和默认 Google
在线翻译路径，独立实现中文 WPF 交互、可修订课程历史、持久化、导出及便携打包。
不是把整个上游 UI 原样复制后只替换文字，也不承诺自动合并上游所有变更。
Windows 字幕已由用户确认识别效果好，因此不再使用旧 Python 客户端的本地 ASR 模型。
旧 Python 3.12 工程和基线均保留不变。

## 0.2.13 紧凑字幕条

字幕条没有系统标题栏。框内 ▶/Ⅱ 开始、暂停、继续；↕ 拖动；⚙ 打开真正的
字幕设置菜单。右下角手柄调宽，文字自动增高；背景透明度不会让字幕文字变淡。
主窗口可以最小化，字幕条与其独立。系统字幕需先设为浮动/叠加显示，再启用
“将 Windows 字幕放到后台”；取消勾选或关闭字幕条可恢复系统窗。

暂停后继续需约2–5秒跳过识别残留，待按钮恢复为Ⅱ后再播放课程，避免漏掉开头。
应用暂停期间Windows自身仍可识别；StudySub不保存这些暂停视口。正式诊断快照
现在仅保留最多16条已接受文本。97项离线检查通过；授权合成音频后台及暂停
验证通过，最终外观/启动/退出已检查。多屏缩放等仍待验收。

## 测试版本发布方式

用户已验收0.2.15字幕体验。后续测试默认直接发布到dist版本目录，运行其中
StudySub.Captions.exe；仅最终分享时显式加-CreateZip才生成ZIP和SHA256。
现有版本目录不会覆盖，以免影响历史数据；每次使用新的PackageName。
音源接入后的跨电脑便携性仍需重新验证。

## 构建和验证

需要 .NET 8 SDK及项目既有Python3.12构建环境（PyInstaller、ProcTap、SoundCard等）。
用户运行成品不需要安装Python或.NET。SDK 可使用项目内 `build/dotnet-sdk/runtime/dotnet.exe`，
不需要改系统 PATH。普通用户运行构建脚本即可；还原运行时包需要网络。

```powershell
.\packaging\test-caption-core.ps1
.\packaging\build-caption-portable.ps1 -PackageName StudySub-Captions-NEW-win-x64
.\packaging\check-caption-upstream.ps1
```

测试默认生成合成导出样本到 `build/captions-validation/`。默认 101 项检查；
额外设置 `STUDYSUB_SNAPSHOT_REPLAY` 为本机合成试验 session JSON 可运行三项实际
快照回放检查，总计 104 项。不要用私人课程数据做自动线上翻译测试。

构建先在独立 build 目录发布，再放入 dist 版本目录，自带 .NET；显式 -CreateZip 才生成ZIP及SHA256，不覆盖旧目录或包。
最终包不包含 data、录音、模型或凭据。发布脚本只改变其进程内的构建环境变量。
SDK/缓存均放在 build，不安装全局依赖。

## 0.2.5 历史验收证据

- 41 项合成/实际快照回归检查通过；发布构建成功。
- 发布程序实际播放三句合成英语后得到三条配对记录，保留完整微积分句子及无标点末句。
- 中文实时界面、双语悬浮、历史页、手工中文编辑及真实 Word 保存对话框已验证。
- 五种导出读回通过；Word 结构/文字检查及 WPS 渲染后的单页图像检查通过。
  默认 render_docx.py 因缺少 LibreOffice 不可用，使用本机 WPS 导出 QA PDF、Poppler 渲染替代。
- ZIP 在新目录解压、从无关工作目录启动，复制合成 data 后恢复三条历史和人工修正，正常关闭已验证。
- Windows 自带语言包依赖、另一台实体电脑、长时间 Canvas 课程及免费服务长期稳定性尚待验证。

## 下一步

先由用户验收 0.2.7 完整句翻译，随后依照 `../docs/AUDIO_SOURCE_PLAN.md` 验证来源选择。按应用隔离音源需另做可行性验证；当前不提供该功能，
也不从 UI 观察时间虚构精确视频时间或说话人身份。新增系统驱动和收费服务需要单独授权。

上游同步的版本锁、适配层边界和 Codex 可复用流程见
`docs/UPSTREAM_CAPTIONS_WORKFLOW.md`。不要用上游更新覆盖本地课程 data。

## 可选合成联网回归

仅在主动设置 `STUDYSUB_ONLINE_SYNTHETIC=1` 时，检查脚本额外发送固定合成
英语到 Google（目前增加 5 项检查）；默认离线测试不会发送网络请求。不要把此变量用于私人课程测试。
证据保存于 `build/captions-validation/sentence-online-evidence.json`。
