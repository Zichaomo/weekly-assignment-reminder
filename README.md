# 每周作业提醒（北化在线）

抓取北化在线的课程作业和测试，合并手动作业，在本地控制台查看、预览和发布提醒。支持 Windows 每周定时推送。

首次在 Windows 上运行时，准备 Microsoft Edge 和 Python 3.10 或更新版本，双击 `setup.bat` 安装依赖，再在控制台中登录并刷新课程。日常双击 `console.bat` 打开桌面版。`console_web.bat` 可单独打开同一套数据的 Web 控制台。源码目录尚未构建桌面发布版时，`console.bat` 会打开 Web 控制台。

- [使用说明](docs/使用说明.md)涵盖部署、账号、预览、推送和排错。
- [开发维护](docs/开发维护.md)涵盖代码结构、接口、本地数据和测试。
- [历史验收](docs/history/验收记录.md)记录早期版本的验收结果。
- [Windows 桌面迁移](docs/ToDoList/Windows桌面迁移方案.md)记录构建、并行验收和回退方式。[Windows 安装即用](docs/ToDoList/Windows安装即用方案.md)记录后续安装包交付方案。

项目使用 [MIT 许可证](LICENSE)。
