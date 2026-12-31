# Android 客户端

这里是 Android 工程根目录。首轮只建立标准应用模块的源码位置，暂未指定应用 ID、SDK 版本、UI 框架或签名配置。

| 路径 | 用途 |
| --- | --- |
| [app/src/main](app/src/main/) | 清单、业务源码和界面资源 |
| [app/src/test](app/src/test/) | JVM 单元测试，例如用[设备列表示例](../../contracts/fixtures/account-devices.json)核对反序列化 |
| [app/src/androidTest](app/src/androidTest/) | 权限、设备存储和界面交互的设备测试 |

初始化工程时将 Gradle 设置和 Wrapper 放在本目录。应用资源只应包含运行必需的文件，测试样例、密钥和本地预览不得进入 APK。
