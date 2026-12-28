# 安全边界与漏洞报告

EmuWarden 在本机回环地址 `127.0.0.1:5037` 代理 ADB 请求，按设备协调读写，防止多个客户端误操作。它不是沙箱，也不提供访问控制。其他本机程序可以直连上游端口、另起 ADB 服务或调用模拟器厂商工具绕过代理。请只在可信环境使用。

EmuWarden 没有遥测。日志和占用记录保存在本机。AI 客户端取得的截图与文字由该客户端处理。

请通过 [GitHub 私密漏洞报告](https://github.com/Jiuhau/emuwarden/security/advisories/new)（Private Vulnerability Reporting）提交受影响版本、复现步骤和影响范围。切勿在公开 Issue 上传本机日志、截图或其他私密信息。私密报告也请先去掉账号、设备串号、路径和凭据。
