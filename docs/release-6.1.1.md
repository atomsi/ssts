# Windows 6.1.1

- 支持导入 JavaScript ZIP 插件包，例如 `Sources-v5.6.zip` 和 `ebook.zip`。
- 普通书源支持搜索、分类、详情/章节、音频地址解析、源设置、请求头及常见网络/WebView 宿主能力。
- 修复 JavaScript 插件导入后未加载书源的问题，并在插件页说明电子书能力范围。
- ZIP 解压增加路径校验；HTTP 错误保留状态码，供插件处理限流和验证响应。
- 本版本不包含 Windows 专用 EPUB 分章或电子书朗读能力。

提供 Windows x64、x86 和 ARM64 独立部署压缩包，目标电脑无需安装 .NET。
