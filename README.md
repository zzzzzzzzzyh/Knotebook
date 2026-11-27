# Knotebook

Knotebook 是面向 Windows 和 Android 的个人知识库及备忘录。当前提交是 1.0 的开发基线，包含一个可以新增、完成和恢复待办的本地参考流程。

## 项目结构

- `src/Knotebook.Core`：数据模型、版本关系、冲突解决、恢复世代及共享数据格式。
- `src/Knotebook.Application`：用例和接口。主应用、侧栏和组件通过这里访问同一套本地逻辑。
- `src/Knotebook.Infrastructure`：SQLite 迁移、事务和待上传队列。开发环境提供内存存储和本地 AI 假实现。
- `src/Knotebook.App`：.NET MAUI 启动、依赖注入、Windows 和 Android 入口以及本地待办参考界面。
- `tests/Knotebook.Foundation.Tests`：使用临时 SQLite 数据库运行验收用例，不需要外部账户。
- `validation`：早期 Android 桌面组件原型。它使用独立应用 ID 和测试数据。

## 构建和自测

安装 .NET 10 SDK 与 MAUI 工作负载。Android 构建还需 Android SDK 和 Java SDK；非默认路径可通过 `AndroidSdkDirectory` 与 `JavaSdkDirectory` 属性指定。

```powershell
dotnet run --project tests/Knotebook.Foundation.Tests
dotnet build src/Knotebook.App -f net10.0-android -p:EmbedAssembliesIntoApk=true
dotnet build src/Knotebook.App -f net10.0-windows10.0.19041.0
```

在应用里新增一条待办，点完成，再从已归档状态恢复。重新打开应用后，待办应仍在。基础验收还覆盖乱序和重复变更、两端冲突、无效批次回滚、覆盖恢复和旧修改保留。

## DS 接入边界

实现功能前从分工计划选择一个工作包。知识库和备忘录页面放在 `App/Features`，共享业务行为走 `Application`，系统入口进对应平台目录。AI 和三家云存储分别实现自己的适配器，当前尚未接入真实账号。平台侧栏、自启、小组件和备份界面也在后续工作包。

- 共享实体、公开接口、数据库迁移、同步协议及恢复规则由框架负责人维护。需要改变时先记录影响范围。
- 保存时要交回所编辑的版本 ID。AI 入库等多条记录的写入通过 `AppendLocalBatch` 一次提交。接收远端变更或合并本地导入时，按批次验证和持久化。上传单条变更使用 `ChangeBatch.ForRevision` 获得稳定批次 ID；仅在远端确认持久化后确认上传。出现并发时保留各自的完整版本，由用户选择。
- 同步编排先检查暂停状态，并确认远端当前世代，再读当前世代的待上传记录。共享替换时先发布完整且有校验值的快照及恢复标记，再同步新世代的后续修改。旧世代的未上传数据保留用于本地找回。
- 备份导入默认合并。覆盖前先展示范围并保存当前备份；明确选择同步替换后才允许调用共享发布流程。仅本机覆盖会暂停同步。
- 凭据走 `ISecretStore`，与业务数据库、同步数据和备份分开。假实现仅供调试，MCP 留待后续版本。
