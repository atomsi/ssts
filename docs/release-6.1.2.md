# Windows 6.1.2

- 修复部分音频服务器未返回有效 `Content-Type` 时播放器报 `mediaType` 不能为空的问题。
- 音频代理优先根据 URL 推断内容类型；无法推断时使用 `audio/mpeg` 兜底。
- 保留 v6.1.1 的 JavaScript ZIP 插件支持和音频播放能力。

提供 Windows x64、x86 和 ARM64 独立部署压缩包，目标电脑无需安装 .NET。
