# 按应用设置字幕音源：最小实测

这是早期最小验证记录。后续已集成0.2.16并完成打包应用真实链路与故障恢复验收，见`docs/ACCEPTANCE_APPLICATION_AUDIO_2026-10-23.md`。

## 2026-10-23结果

**本机一次固定合成识别实验通过，尚未接入主程序。** 系统默认始终为Senary扬声器，只临时把新启动的Windows实时字幕应用的Console/Multimedia输出偏好设为CABLE。

1. 先用三个自有测试进程验证设置范围：同一EXE路径的两个实例共享该偏好；另一目录相同文件名的实例没有受到影响。三个实例的偏好恢复为原来的null，默认角色不变。
2. 不创建音频会话的首次查询返回E_INVALIDARG，普通用户环境也相同；均在修改前停止。改为waveOutOpen注册无声输出会话后成功，始终不提交音频缓冲。这支持该实验需要音频会话的判断，不是全部应用身份规则的证明。
3. 用户暂停其他音频、关闭系统字幕；启动自有字幕PID33472。用户确认英语（美国）就绪、包含麦克风未勾选。先保存三个应用偏好null，再设置两个角色CABLE并读回核对。
4. 新的`--test-caption-app-route`入口：自有目标播放器PID5744从扬声器播放，进程副本送CABLE；捕获/转发停止后，独立干扰只从扬声器播放。601440帧，26.312秒，两个播放器均退出0，无麦克风、无PCM落盘。
5. 用户明确观察：只有第一段neural network/derivative出现字幕，第二段purple elephants/secret marker没有字幕。记录为本次有条件识别隔离通过，不证明所有应用、每次重启或其他Windows版本。
6. 应用偏好恢复为三个null后关闭自有字幕实例；三个默认角色全程及末尾均为Senary。再次独立读取默认值一致，两个测试PID不存在。

汇总证据：`build/audio-routing/caption-app-route-observation-20261023.json`。
原始声音记录：`caption-app-route-result.json`；设置记录：`caption-app-route-20261023-01/result.json`；范围记录：`app-scope-20261023-03/result.json`。
原始工具的recognitionVerified仍为false，人工观察记录另存，不用进程退出码冒充识别验收。

## 工具和恢复边界

`AppRouteScope`是项目内独立.NET8控制台实验，使用已有SDK，不安装依赖。`inspect`只读当前默认和自身偏好；`scope`仅创建/修改自有、唯一目录的测试EXE；`caption`拒绝附着已有字幕进程，仅启动并验证系统路径的自有实例。

`caption`在新build目录写before.json，最多180秒等ready.signal，然后临时修改应用偏好；最多90秒等done.signal/cancel.signal，再finally逐项恢复、读回验证、关闭自有实例。**进程硬终止/系统崩溃仍可能留下持久偏好**，生产接入前需补跨启动恢复；不要把finally当作崩溃保护。如果恢复失败，保留该字幕进程供修复并报错，不提前销毁唯一恢复入口。

不改系统默认、不调用清空全部应用偏好、不改日常浏览器身份或音频设置。测试时不运行主StudySub，翻译与历史未验收。新音频模式要求物理默认、顺序干扰，另存结果，旧成功结果不会覆盖。13项离线检查通过；C#编译通过（复用旧EndpointRetentionGuard的5项可空性警告，无错误）。

## 复现（需有人观察，先暂停其他音频）

- 以现有`build/dotnet-sdk/runtime/dotnet.exe`、离线`desktop/NuGet.Config`编译AppRouteScope.csproj到`build/audio-routing/app-route-bin`；apphost运行时设置进程局部DOTNET_ROOT指向该runtime。
- `StudySub.RouteScope.exe caption <物理ID> <CABLE ID> <build/audio-routing下全新目录>`。
- 人工确认窗口、英语美国、无麦克风；创建该目录ready.signal。等APP_ROUTE_APPLIED及state.json读回确认，再运行：

```powershell
.\.venv\Scripts\python.exe -X utf8 experiments/AudioRoutingProbe/probe.py run --target-id '<CABLE ID>' --physical-id '<物理ID>' --capture-selected --test-caption-app-route
```

- 结束即创建done.signal触发恢复，核对result.json及独立默认读值。不要重用旧目录/信号。用户按实际字幕回答；没有字幕或没看清不能判通过。

## 依据及后续

微软[字幕FAQ](https://support.microsoft.com/en-us/accessibility/windows/use-live-captions-to-better-understand-audio)说明默认输出设备，但没有保证本实验的按应用覆盖。
Windows内部AudioPolicyConfig的ABI事实参考[EarTrumpet接口声明](https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/Interop/MMDeviceAPI/IAudioPolicyConfigFactoryVariantFor21H2.cs)和[调用入口](https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/Interop/Helpers/AudioPolicyConfigFactoryImplFor21H2.cs)。此处自行写互操作实验，未引入EarTrumpet依赖或复制其完整实现。[上游许可](https://github.com/File-New-Project/EarTrumpet/blob/master/LICENSE)有排除主体条款，不将其标记为无附加限制的标准MIT依赖。内部接口不是微软稳定公开契约，系统升级兼容性需另验。

下一步把已通过的**自有Edge进程捕获**接到本次字幕应用路由，再验目标/干扰、听音、StudySub翻译和历史。保持系统默认物理输出，不接管所有日常应用的路由。完成识别链路与跨启动恢复后，再考虑主界面音源选择；麦克风/真实私人课程/跨电脑迁移另行验收。
