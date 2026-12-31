# 跨端公共契约

这里为 Windows 客户端、[Linux 桌面端](../desktop/linux/README.md)、浏览器扩展和移动端集中维护接口定义和合成样例。服务端仍在 [server](../server/)，本目录不部署服务，也不存放令牌或真实用户数据。

## 设备列表

| 文件 | 用途 |
| --- | --- |
| [OpenAPI 定义](api/account-devices.openapi.json) | 已有的 `GET /api/v1/account/devices`，使用当前登录会话的 Bearer 令牌，无请求体 |
| [响应结构](schemas/account-devices.schema.json) | JSON Schema，时间为 Unix 秒，设备名允许空字符串 |
| [成功响应样例](fixtures/account-devices.json) | 使用合成标识演示多设备列表，当前设备位于第二行 |

以 `isCurrent` 判断当前设备，以 `maxDevices` 显示服务端当前上限。不要用列表位置推断本机，也不要把样例中的上限写入客户端。收到 401 时按登录失效处理，不依赖特定的错误正文。

路由、字段与排序分别对应[账号接口](../server/FastTranslation.Server/Api/AccountEndpoints.cs)、[响应类型](../server/FastTranslation.Server/Api/Contracts.cs)和[设备存储](../server/FastTranslation.Server/Storage/AccountStore.Devices.cs)。变更已有契约时一并核对服务端测试、受影响客户端和示例。只收录已实现的接口。
