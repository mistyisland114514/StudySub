# StudySub

StudySub 是面向 Windows 的实时双语字幕工具。桌面程序与浏览器扩展配合 Windows 实时字幕，对识别到的文字进行翻译和显示。

## 下载与安装

在 [Releases](https://github.com/mistyisland114514/StudySub/releases/latest) 下载最新 Windows x64 安装程序。运行安装程序后，根据首次设置说明准备 Windows 实时字幕及浏览器连接，并在 Edge 或 Chrome 扩展管理页加载安装目录中的 `extension` 文件夹。部分音源需要 VB-CABLE。

当前版本为开发候选，真实设备上的字幕识别、浏览器授权与视觉效果仍需验证。连接成功不代表已经捕获到声音或生成字幕。

## 数据与隐私

音频在本机处理；字幕文字会发送到所选翻译服务，并可能保存到本机历史记录。请在使用前查看软件中的“使用与隐私”说明。

## 开发

桌面程序位于 `desktop/`，浏览器扩展位于 `extension-captions/`，测试位于 `tests/`。Python 项目基线为 3.12。桌面程序目标为 .NET 8 Windows。

## 许可

本项目尚未指定整体开源许可证。第三方代码和资源的许可、声明见其各自目录中的许可证和 NOTICE 文件。
