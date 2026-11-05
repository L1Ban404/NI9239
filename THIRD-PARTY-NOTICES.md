# 外部依赖与商标

本仓库自写源码、脚本与文档按 [MIT License](LICENSE) 开源。Release 仅分发本项目构建的程序和说明，不附 NI 或 Microsoft 的驱动、运行时或开发工具。

- NI-DAQmx、NI Package Manager 及其依赖属于 NI 的独立软件，受各自许可和 EULA 约束。`driver/` 的脚本从 NI 官方网站下载这些组件，MIT 许可不授予第三方组件的再分发权。
- 程序引用 Windows 已有的 .NET Framework 系统程序集，并通过 P/Invoke 调用系统安装的 NI-DAQmx C API（`nicaiu.dll`）。这些外部组件遵守各自许可。
- NI、NI-DAQmx、CompactDAQ 及相关名称归其权利人所有。本项目是独立项目，不代表 NI 官方产品、认证或背书。

仓库与 Release 不含实验记录、硬件序列号、本机驱动诊断日志或 NI 安装包缓存。
