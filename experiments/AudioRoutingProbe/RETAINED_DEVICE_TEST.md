# 下一项：系统字幕是否保持读取原端点

状态：2026-10-23已实际完成；本机“保持只读取CABLE”的假设被否定。沿用已授权的固定合成内容和临时默认输出切换，不用麦克风、不读私人课程、不改主应用。

## 实际结果

- 三个播放角色起始均为Senary。首次快捷键未出现窗口；取消并核实恢复，发现昨天旧字幕实例63732，已核实路径后关闭。未在这一步播放。
- 第二次临时CABLE时直接启动新实例720；用户确认窗口可见、英语（美国）就绪。随后恢复并核对三个原播放角色，再开始音频。
- 固定目标转发595200帧，第一阶段与第二阶段独立播放均退出0，合计26.468秒。第二阶段前捕获/转发已经停止，只有物理扬声器的干扰英语。
- 用户明确观察到两段英文字幕，因此不能保持独占CABLE。该观察不能进一步证明Windows内部的全部设备选择机制，但足以否定此简化路径。
- 实验后角色仍为原Senary，测试播放器退出，自行启动的字幕实例已关闭。原始结果和人工观察分别保存到 `retained-device-result-20261023.json` / `retained-device-observation-20261023.json`。不重复同一假设。
- `EndpointRetentionGuard.cs`已编译并实测：先保存三个角色，只临时改变Console/Multimedia，收到释放信号或最多180秒后恢复；本轮两次释放恢复均验证。依赖进程正常运行/执行finally，不能宣称硬终止或系统崩溃时也必然恢复。

后续先评估应用输出固定的实际作用范围、默认CABLE下其他新应用是否会混入，以及精确恢复。仅固定目标应用的输出，不能自动保证其他应用不直接流入系统默认CABLE。若需要持续接管全系统应用路由，应先重新评估维护成本与用户影响，再扩大范围。

## 为什么先验证

浏览器进程捕获已经通过。但仅将系统默认输出改为CABLE，不能保证普通应用仍从扬声器发声，也不能保证其他应用不会直接混入CABLE。因此先验证一个尚未证实的简化方案：字幕在CABLE默认时启动，随后默认恢复扬声器，它是否仍监听CABLE。

微软说明字幕使用默认声音输出设备；并未在这里证实本实验所需的端点保持行为：[官方说明](https://support.microsoft.com/en-us/accessibility/windows/use-live-captions-to-better-understand-audio)。不能将推测记录为支持功能。

## 有人值守的实验次序

1. 核对设备ID，保存三个默认播放角色。确认其他音视频暂停，系统字幕为英语（美国）。
2. 临时默认输出改CABLE，启动系统字幕并确认就绪；立即恢复之前的三个物理默认角色并核对。整个阶段不播放内容。若无法保证恢复或就绪，停止。
3. 保持系统字幕运行，不关闭重开。运行下方入口：它会先检查当前默认就是physical，再由自有目标播放器从physical发声，并只将其进程副本送入CABLE。
4. 阶段1是neural network/derivative目标语音。阶段2在捕获停止、目标结束后，只在physical播放purple elephants/secret marker干扰；阶段2不向CABLE发送。不能让两段语音重叠后凭识别器选择性输出判断隔离。
5. 如果阶段2出现干扰标记，端点保持假设不成立。若阶段1有目标、阶段2无新干扰，且两个播放阶段和CABLE转发均成功，则在同样条件下复核后才能标记该端点保持路径可用。无字幕、看不清变化或播放失败都算未确定，不能误判通过。

```powershell
.\.venv\Scripts\python.exe experiments/AudioRoutingProbe/probe.py run --target-id '实际CABLE ID' --physical-id '实际物理ID' --capture-selected --test-retained-device
```

仅在前两步已完成后运行。入口本身不切设备、不启动系统字幕、不修改识别设置。两个播放阶段各上限20秒、总约25秒；结果保存到独立的`build/audio-routing/retained-device-result.json`，不覆盖旧的成功转发结果；`captionDeviceRetentionVerified`默认false，人工观察另记。

不通过时先记录结果，再评估应用输出固定及精确恢复。不应把浏览器直接输出CABLE、再监听回扬声器的方案当作任意应用隔离已成立。

## 后备资料（未引入代码、未修改应用路由设置）

[EarTrumpet实现](https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/Interop/Helpers/AudioPolicyConfigFactoryImplFor21H2.cs)使用Windows内部AudioPolicyConfig接口进行应用设备设置。它是后备调查线索，需另外验证设置是否按应用身份持久化并影响同程序其他实例、以及精确恢复能力。[当前许可证](https://github.com/File-New-Project/EarTrumpet/blob/master/LICENSE)包含主体排除条款，不能未经审查直接记作标准MIT依赖。
