# Knotebook

Knotebook 是一款面向 Windows 和 Android 的个人知识导图与待办应用。你可以把学习笔记整理成可搜索的导图，也可以在电脑侧栏或手机桌面上查看和完成待办。数据优先保存在本机，需要跨设备使用时再开启同步。

> **开发预览**：目前从源码构建。知识整理、备份和冲突处理已有自动化测试，桌面入口与第三方服务仍需在实际设备和账号上验收。

想了解 1.0 的功能范围、技术选型和验收标准，可以查看[产品设计书](docs/product-design.md)。

## 能做什么

- **整理和查找知识**：创建主题和知识点，通过导图、层级列表或全文搜索找回。可以手动录入，也可以用 DeepSeek 或 OpenAI 拆解长文、建议归类。默认可以先改好再入库，原文会保留。
- **管理待办**：分为普通待办和可设截止日期的长期任务。完成后进入归档，还可以恢复到原列表。
- **从桌面操作**：Windows 使用贴在屏幕右侧的可折叠侧栏，支持随登录启动。Android 使用主屏幕小组件。两端都设计了列表切换、直接勾选和手动同步。
- **离线与同步**：断网时仍可记笔记、搜索和勾选待办。可选 OneDrive、Google Drive 或 Notion；两台设备同时改了同一条记录时，会保留两个版本供选择。
- **把数据带走**：可以把数据导出为 `.knotebook` 备份。导入默认合并。覆盖前会展示影响范围、保留当前备份，并请你明确确认是否同步这次替换。

## 开始使用

1. **先用本地功能。** 打开应用即可在「知识库」创建主题和知识点，在「备忘录」新增、完成和恢复待办。本地使用无需登录。
2. **按需开启 AI。** 在「设置」选择 DeepSeek 或 OpenAI，输入支持 Chat Completions JSON 模式的模型 ID 和自己的 API 密钥，再返回知识库选择「整理长文」。
3. **按需开启同步。** 在两台设备上选择同一个服务，并连接同一份存储。OneDrive 需要个人账号的应用目录权限；Google Drive 需要 `drive.appdata` 权限；Notion 需要可读写的内部集成令牌，并填写已授权的数据源 ID。
4. **添加桌面入口。** Windows 右侧入口可展开待办侧栏。Android 在启动器的组件列表中添加「Knotebook 待办」。备份与恢复入口都位于应用的「设置」。

OneDrive 和 Google Drive 当前采用手动填写授权凭据的方式。配置匹配的 OAuth 客户端与刷新令牌后可自动续期，暂未提供应用内浏览器登录。API 密钥和存储凭据保存在设备的安全存储中，不进入同步数据或备份。

## 整体架构

![Knotebook 整体架构图。主应用和桌面待办共用业务逻辑，连接本机 SQLite、AI 整理、本地备份和同步服务。同步服务独立连接可选的在线存储。](docs/assets/knotebook-architecture.png)

知识和待办先存入各设备的本机 SQLite。开启同步后，Knotebook 交换变更、比较版本和处理冲突，在线存储负责保存同步数据。

## 从源码构建

安装 .NET 10 SDK 和 .NET MAUI 工作负载。Android 还需要 Android SDK 和 Java SDK。Windows 需要匹配的 Windows App SDK 运行时，也可以构建自包含的 Windows 版本。

```powershell
dotnet workload install maui
dotnet run --project tests/Knotebook.Foundation.Tests
dotnet build src/Knotebook.App -f net10.0-android -p:EmbedAssembliesIntoApk=true
dotnet build src/Knotebook.App -f net10.0-windows10.0.19041.0 -p:WindowsAppSDKSelfContained=true
```

Android SDK 或 Java SDK 安装在非默认位置时，可分别传入 `-p:AndroidSdkDirectory=...` 和 `-p:JavaSdkDirectory=...`。

自动化验收无需申请线上账号，使用临时 SQLite、模拟 AI 和内存云端测试待办归档、知识点原文、备份回读和双端冲突处理。真实账号的授权、读写和续期，以及 Windows 侧栏、自启和 Android 组件的冷启动交互，应在目标环境单独验收。

## 项目结构

- [Knotebook.Core](src/Knotebook.Core) 定义数据模型、版本规则和备份协议。
- [Knotebook.Application](src/Knotebook.Application) 实现知识、待办、同步和备份用例。
- [Knotebook.Infrastructure](src/Knotebook.Infrastructure) 实现 SQLite、备份文件和第三方服务适配器。
- [Knotebook.App](src/Knotebook.App) 提供 MAUI 界面和 Windows、Android 的原生入口。
- [tests](tests) 存放基础验收用例，[validation](validation) 保留独立的小组件原型。

开发时，页面和桌面入口通过共享用例读写数据。保存带上编辑时的版本 ID，多记录写入用 `AppendLocalBatch`，同步上传用 `ChangeBatch.ForRevision` 生成稳定批次。修改公共接口、数据库迁移、共享协议或恢复规则时，先核对双端影响。MCP 计划留到后续版本。
