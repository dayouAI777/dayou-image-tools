# 大有图片工具发布流程

从 1.3.14 起，客户端从 [Gitee 发行版](https://gitee.com/dayouAI777/daya-image-viewer/releases/latest) 检查和下载更新。原 GitHub 仓库的 1.3.14 发行版仅用于把旧版客户端带到 Gitee。

## 发布后续版本

1. 更新 setup.iss、AssemblyInfo.cs 和 UpdaterAssemblyInfo.cs 的版本号，并添加对应的 RELEASE_NOTES_vX.Y.Z.md。
2. 提交改动，从同一个提交运行 build.cmd，并用 Python 生成版本对应的更新包。也可以用 Inno Setup 构建完整安装程序，供首次安装使用。
3. 在 PowerShell 7 中运行以下示例。发布工具可以提示在本机隐藏输入 Gitee 令牌，也可以从当前进程的 GITEE_RELEASE_TOKEN 读取已有授权。

    python tools/make_update_package.py --version 1.3.15 --output bin/dayou-image-tools-v1.3.15.dayouupdate
    pwsh -File tools/publish_gitee_release.ps1 -Version 1.3.15 -Package bin/dayou-image-tools-v1.3.15.dayouupdate -PushSource

可用 -Installer 参数一并发布 dayou-image-tools-setup-vX.Y.Z.exe。工具会确认 Gitee main 对应当前提交，创建预览发行版，上传后匿名下载核对 SHA-256，最后转为正式版。校验出现错误时，发行版不会转为正式版。修正后可用同一个包重试。

Gitee 的发行版标签必须是 vX.Y.Z，更新包必须命名为 dayou-image-tools-vX.Y.Z.dayouupdate。发布工具会在说明中附上 SHA256 (附件名): 哈希值，供升级器校验。应保持更新仓库和发行版附件可匿名下载。

## 1.3.14 迁移补丁

1. 先在 Gitee 上传并确认最新正式版的补丁能匿名下载。
2. 再向原 GitHub 仓库的 main 推送同一个 1.3.14 提交，触发原有自动发布流程。旧版更新中心仍从该 GitHub 发行版拿到最后一次迁移补丁。
3. 旧版无法连接 GitHub 时，从 Gitee 下载 1.3.14 更新包，在旧更新中心选包安装。升级完成后点击“关闭并启动”，随后启动的主程序会替换升级器。

1.3.4 至 1.3.13 可安装迁移补丁。1.3.3 及更早版本需要使用完整安装程序升级一次。
