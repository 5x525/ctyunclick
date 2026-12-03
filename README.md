# ctyunclick v3.1：手动登录 + 每日积分 + Click 三通道协议级保活

在 `5x525/ctyunkeep` v1.2 基础上扩展，并独立为 `5x525/ctyunclick` 仓库：**一个 `ClickKeepAlive.exe` 里同时具备**

- 托盘常驻、前台手动登录（滑块验证码）、账号密码不落盘、多账号
- 每日 9:00~10:00 随机时刻领取积分
- 本地 F15 保活、云端实例换票（自愈拉起）
- **Click MAIN / DISPLAY / INPUTS 三通道 + 假鼠标协议级保活**

另外附带云电脑 guest 内静默保活脚本作为备选方案。Windows 自带 csc 可编译，C# 5，无需 NuGet。

> **v3.0 关键变化**：登录、积分与 Click 三通道全部合并进同一个 exe，不再需要先单独运行另一个程序生成 token。统一版启动后，后台监控线程每 15 秒扫描 `keepalive_token_*.txt`；你在本程序托盘里手动登录成功、写出 token 后，**15 秒内自动为该账号建立三通道**。token 失效重新登录也会自动重建会话。

> **重要结论**：v2.1 的 HTTP 云端保活（`instance/list` / `refresh` / `heartbeat` / `connect`）只能让实例保持“可连接”，**不能可靠阻止云电脑因桌面长时间无真实输入而休眠/关机**。真正有效的是维持一条正式 Clink 桌面会话并持续投递假鼠标，或在云电脑 guest 系统内注入真实输入。

## 一、v2.1 重要变更：登录改为手动前台

参考 `uvwt/CtyunHelper` 的交互思路——**验证码展示给用户手动处理**，并进一步做到**账号密码也不落盘**：

- **不再读取 pw.txt**：账号密码完全由你在托盘菜单的「手动登录」窗口里填写，程序不读取任何密码文件。
- **滑块手动拖动**：程序拉取滑块验证码（背景图 + 小拼图块），把**深色小拼图块叠加显示在背景图上**，图下方有滑动条；拖动滑块或直接在图上拖动拼图块，把它移到白色描边的缺口处即可；另提供「自动对位（辅助）」一键定位。程序据此完成校验，不依赖自动识别算法。
- **v3.1 修复**：此前登录窗口里滑块始终拖不动（`captchaImage` 载入后被置空，却被当作“是否就绪”的判据，导致滑动条一直处于 Disabled 状态、点图/拖动直接 return、登录永远提示“请先获取验证码”），而且原来的 TrackBar 值域被压缩，1px 拖动不等于 1px 位移，即使能拖也常常对不准。现已改为自绘像素级滑块 + 图上直接拖动，并把拉取/校验/登录全部移到后台线程。
- **密码只留内存**：输入后仅用于本次登录，不写入任何文件；登录成功立即从输入框清除。
- `accounts.txt` 只保存**账号名**（不含密码），用于启动时恢复会话；每个账号一个 `keepalive_token_<账号>.txt` 缓存 JWT，缓存有效时静默保活，不打扰你。
- Token 失效时**不会自动弹窗**，只记日志；需要你右键托盘 → 手动登录。

## 二、功能一览

| 模块 | 说明 |
|---|---|
| 手动登录 | 托盘菜单打开窗口：填账号 + 密码 + 看滑块图点缺口 → RSA-OAEP-SHA256 封装 AES 密钥 + AES-128-GCM 加密密码 → `accountNameLogin` → 换回 `operationToken`(JWT) |
| 每日积分 | 每天北京时间 **9:00~10:00 之间随机一个时刻**自动领 `checkTask?type=daily_login`（100 积分/天），当天只领一次；托盘可随时手动领 |
| 本地保活 | 原 F15 脉冲（100±19 秒随机）+ 防睡眠/防息屏 |
| 云端实例保活 | 每 **300±25 秒**（275~325 秒随机）：`instance/list` → 关机/排队时 `instance/start` 拉起 → `refresh`/`heartbeat` → `instance/connect` 换票 |
| 多账号 | 支持多个账号同时云端保活：反复打开「手动登录」，每次填不同账号即可添加；每个账号独立 JWT 缓存、独立积分领取、独立实例保活，互不干扰 |
| 凭据缓存 | 仅缓存 JWT（不含密码）；失效后手动重登 |

## 三、接口链路（社区逆向：teleagent-dashboard / agent-auto-signin）

登录域 `https://www.teleai.com.cn/teleai-api`：
1. `GET /upms/public/auth/getRsaPublicKey` → 公钥 + keyId
2. `POST /upms/public/captcha/get`（blockPuzzle）→ 滑块原图 / secretKey / token
3. 你点击缺口 → `POST /upms/public/captcha/check` → `captchaVerification`
4. `POST /upms/public/auth/accountNameLogin` → `redirectUri`
5. `GET redirectUri` → `Set-Cookie: operationToken`

业务域 `https://agent.teleai.com.cn/superCowork/sapi`（Cookie: `operationToken=<JWT>`）：
- 积分余额 `GET /user/portal/companyStore/userCenter`
- 每日任务 `GET /user/portal/companyStore/v3/checkDayTask?theme=light`
- 领取积分 `GET /user/portal/companyStore/checkTask?type=daily_login`

实例域 `https://agent.teleai.com.cn/teleagent-manager/v1`：
- `GET /instance/list`、`POST /instance/{start,refresh,heartbeat,connect,...}`、`GET /service/status`
- 状态码：`100/4`=运行中，`3`=关机，`5`=排队

## 四、编译（v3.0 统一版）

已用 Windows 自带 .NET Framework 4 的 csc 在本机编译验证通过（退出码 0），并做过 60+ 秒实机运行测试。

```powershell
python .\build_unified.py
```

等价的手工命令（`UnifiedMain.cs` 为统一入口，`KeepAliveTray.cs` 提供托盘/登录/积分，`ClickKeepAlive.cs` 提供三通道）：

```powershell
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /out:ClickKeepAlive.exe /main:UnifiedMain `
  /reference:System.dll `
  /reference:System.Windows.Forms.dll `
  /reference:System.Drawing.dll `
  /reference:System.Numerics.dll `
  /reference:System.Core.dll `
  UnifiedMain.cs KeepAliveTray.cs ClickKeepAlive.cs
```

`KeepAliveTray` / `ClickKeepAlive` 两个顶层类名不同、嵌套类互不可见，因此**无需命名空间隔离**；`/main:UnifiedMain` 指定唯一入口。合并后仓库只保留这一套源码和一个 exe，合并前的独立托盘 exe 及其编译脚本已删除。

### 云编译（GitHub Actions）

本仓库自带云编译配置，不需要本地安装编译器：

| 工作流 | 触发 | 产出 |
| --- | --- | --- |
| `.github/workflows/build.yml` | push 到 `main` / PR / Actions 页手动 `workflow_dispatch` | 在 `windows-latest` 上用系统自带的 .NET Framework 4 `csc.exe` 编译 `ClickKeepAlive.exe`，校验 PE 头，把 exe + 源码 + guest 脚本 + README 打成 zip，上传为 artifact `ctyunclick-v3.0` |
| `.github/workflows/release.yml` | 推送 `v*` tag | 编译后自动创建 GitHub Release，附带 exe 和 zip |

在 Actions 页面手动运行 build 工作流后下载 artifact，或直接到 Releases 页面取 exe 即可。

## 五、使用步骤

1. 从 Releases 下载 zip（或在 Actions artifact 里取），解压后双击 **`ClickKeepAlive.exe`** —— 无控制台窗口，任务栏托盘出现盾牌图标，Click 后台监控线程同时启动。
2. 右键托盘图标 → **手动登录（账号+密码+滑块）**。
3. 在窗口里填账号、密码 → 窗口会自动拉取一张验证码（也可点「获取/刷新验证码」换一张）→ **拖动图片下方的滑动条，或直接在图上拖动拼图块，把它移到白色描边的缺口处**（看不清时可点「自动对位（辅助）」，再手动微调）→ 点「登录」。
4. 登录成功后自动写出 `accounts.txt`（只有账号名）和 `keepalive_token_<账号>.txt`；**15 秒内 Click 自动为该账号建立三通道**，无需再运行别的程序。
5. 多账号：再次打开手动登录窗口（账号框每次留空），填入第二个账号登录即可累加；每个账号独立 token、独立 Worker、独立积分领取，互不覆盖。
6. Token 失效时托盘状态变「待手动登录」，重复第 2 步；重新换票后 Click 会自动重启对应 Worker。

托盘菜单：
- 手动登录（账号+密码+滑块）
- 立即本地保活一次（F15）
- 立即云端保活一次（实例+换票）
- 立即领取今日积分
- **Click 三通道保活（已启用）** —— 勾选开关，可临时停用正式会话
- **Click 状态 / 立即重连** —— 查看账号数/就绪数，并触发一次重连
- 打开日志
- 开机自动启动
- 退出保活

双击托盘图标 = 本地保活一次。随机领取时刻记录在 `heartbeat.log`（`today's random claim time set to ... Beijing`）。

文件位置（都在 exe 同目录）：
- `heartbeat.log` —— 托盘/登录/积分/本地保活日志
- `click-keepalive.log` —— Click 三通道、假鼠标、ACK 日志
- `accounts.txt` —— 账号名清单（无密码）
- `keepalive_token_<账号>.txt` —— JWT 缓存（含登录态，勿外传）
- `click-data/` —— 每账号独立 deviceCode

## 六、Click 协议级保活（已并入统一版 `ClickKeepAlive.exe`）

这是 v3.0 的“真保活”内核，与托盘登录/积分运行在同一个进程里，目标是让平台认为**桌面上有人正在操作**，而不只是调用了管理接口。

### 6.1 原理

1. 后台监控线程每 15 秒扫描 exe 同目录的 `keepalive_token_<账号>.txt`（由本程序托盘手动登录生成，**不读取密码**）：新账号 → 起 Worker；token 变化（重新登录）→ 重启 Worker；文件删除 → 停 Worker。首次运行没有 token 也不会报错，登录后自动接管。
2. `instance/list` 获取实例；若 `status=3`（关机）则 `instance/start` 并等待就绪。
3. `instance/connect` 拿到 `connectURL`，解析其中 token。
4. 调用 `https://desk.ctyun.cn:8810/api/desktop/client/getConnectDataByToken` 完成 RSA/AES 协商，取得桌面 ID、网关、mTLS 证书和 SPICE ticket 参数。
5. 建立三条 WebSocket：
   - `MAIN`：`wss://<网关>/clinkProxy/<desktopId>/MAIN`，5 秒心跳，发 `112` 登录信息。
   - `DISPLAY`：30 秒心跳，发 `101` 画面订阅。
   - `INPUTS`：30 秒心跳，发 `103` 输入初始化，并按周期投递假鼠标。
6. 每 30 秒发送一批 4 条鼠标包，每条间隔 250ms；服务端每批回 1 条 `111` ACK。

### 6.2 用法

直接双击 `ClickKeepAlive.exe` 即可（托盘程序，无控制台）。首次使用走托盘「手动登录」，之后所有账号自动进入三通道保活。

可选命令行参数：

- `-noproxy`：强制直连（默认已是直连，显式指定用）。
- `-useproxy`：改用系统代理连接网关；仅在直连失败时尝试。
- 直连只作用于 **Click 自己的 HTTP 与 WebSocket**，不改全局 `WebRequest.DefaultWebProxy`，因此不会影响托盘的登录/积分请求。

日志：`click-keepalive.log`（exe 同目录，超过 512KB 自动轮转为 `.old`）；托盘侧日志在 `heartbeat.log`。

已验证输出（统一版，真实 token）：

```text
16:51:43 === ClickKeepAlive v1.0 unified-tray starting ===
16:51:43 token monitor every 15s; noProxy=True (WS+own HTTP direct, tray HTTP untouched)
16:51:58 worker started for t13793845615 (unified tray)   ← 模拟登录写出 token 后 15 秒内自动发现
16:52:01 [MAIN] READY (auth ok), heartbeat 5000ms
16:52:01 [t13793845615] MAIN_INIT mouseMode=CLIENT(pos) session=...
16:52:01 [DISPLAY] READY (auth ok), heartbeat 30000ms
16:52:01 [INPUTS] READY (auth ok), heartbeat 30000ms
16:52:01 [t13793845615] ALL THREE CHANNELS READY (mouse sent=0 ack=0)
16:52:32 [t13793845615] fake mouse batch #1 sent=4 total=4 ack=0
```

同时 `heartbeat.log` 确认托盘侧正常：`ctyunkeep v3.0 starting, accounts=1`、每日积分随机时刻、积分领取 `HTTP 200`、本地 F15 心跳、云端实例换票 OK。

### 6.3 行为边界

- 该程序会建立**正式桌面会话**，可能把你手动打开的官方客户端顶下线；检测到 `119`（会话被接管）或认证失败时，会退避 30 分钟再重连。可在托盘菜单临时停用 Click。
- `mouseMode=CLIENT(pos)` 时发绝对坐标鼠标包（`112`）；`SERVER(rel)` 时发相对鼠标包（`111`）。
- 心跳和假鼠标都经过同一个发送锁，避免并发写 WebSocket。
- 服务端 `111` ACK 有一批左右的延迟（日志里常见第 1 批 `ack=0`、第 2 批 `ack=1`），但输入包确实送达；保活效果由会话持续存在体现。
- 若你只是想让云电脑别休眠、又希望随时自己用桌面，优先用下面第七节的 guest 脚本。

### 6.4 重新编译

见第四节 `python .\build_unified.py`。三个源码文件均为 C# 5，引用 `System.dll`、`System.Windows.Forms.dll`、`System.Drawing.dll`、`System.Numerics.dll`、`System.Core.dll`，无需 NuGet。

## 七、云电脑 guest 内静默保活（备选方案）

当无法长期占用 Click 会话时，可在云电脑内部以普通登录用户身份安装一个隐藏计划任务，直接注入真实输入。

### 7.1 安装

把 `install-guest-keepalive.ps1`、`guest-keepalive.ps1`、`run-hidden.vbs`、`uninstall-guest-keepalive.ps1` 四个文件放到同一目录，然后在云电脑内用**普通登录用户 + 管理员权限**的 PowerShell 执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\install-guest-keepalive.ps1
```

安装器会：
- 复制三个运行文件到 `C:\Tools\TeleAgentKeepAlive`；
- 注册隐藏计划任务 `TeleAgentGuestKeepAlive`，登录时以 `Interactive` 用户令牌启动；
- 使用 `wscript.exe //B //Nologo` + VBS `Run(..., 0, False)`，不弹控制台窗口；
- 把卸载脚本也复制到同一目标目录。

脚本每 300 秒 + 0~30 秒随机抖动执行一次：1px 鼠标往返 + F15 + `SetThreadExecutionState`。日志是 `C:\Tools\TeleAgentKeepAlive\guest-keepalive.log`。

### 7.2 卸载

在云电脑内执行：

```powershell
& 'C:\Tools\TeleAgentKeepAlive\uninstall-guest-keepalive.ps1'
```

默认保留日志；如需一起删除日志：

```powershell
& 'C:\Tools\TeleAgentKeepAlive\uninstall-guest-keepalive.ps1' -RemoveLog
```

卸载会停止并删除计划任务、结束残留隐藏 PowerShell、删除脚本文件；目录为空时也会删除目录。

## 七点五、滑块为什么之前拖不动 / 坐标是怎么算的

**根因**：`LoginForm` 拉取验证码后立即把原始字节 `captchaImage` 置空（省内存），但后续 `SetBusy`、`OnPicClick`、`OnSliderScroll`、`OnLogin` 仍然用 `captchaImage == null` 判断“验证码是否就绪”。于是：

- `SetBusy(false)` 里 `slider.Enabled = (!value) && (captchaImage != null)` 恒为 `false` → 滑动条一直是灰的、拖不动；
- 点图片、拖滑块的入口都 `if (captchaImage == null) return;` → 即使强行拖动也不会有任何反馈；
- 点「登录」永远提示“请先获取验证码”。

**第二个坑**：WinForms 的 `TrackBar` 把 `0..Maximum` 映射到“控件宽度 − 滑块宽度”的行程，值不等于像素。0..434 的值域实际只有约 410px 行程，误差可达十几像素，而服务端容差实测只有 ±5px。

**现在的坐标规则**（已用真实接口逐点验证）：

- 拼图块按 `x` 像素平移，**1px 拖动 = 1px 位移**，提交的 `x` 就是拼图块左上角的像素偏移；
- `y` 固定为 **5**：该接口只接受 `y≈5`，填缺口真实纵坐标反而返回 `6111 验证失败`；
- 服务端对 `x` 的容差约 **±5px**（偏差 6px 起失败），所以滑动条必须是像素级的。

## 八、已知限制与风险

- **接口非官方**：平台接口为社区逆向所得，随时可能变更（2026-11 曾有签名升级导致旧实现 40104）；变更会记到日志，需跟进社区更新。
- **滑块需手动**：每次登录要你亲自拖动滑块对准缺口，换取更高的通过率；认不出缺口时点「刷新验证码」重试。
- **账号安全**：密码不落盘；但 JWT 缓存文件含登录态，`accounts.txt` 含账号名，均勿外传。
- **合规**：仅用于你自己有权使用的账号，遵守平台条款；本项目非官方，与天翼云/中国电信无关。
- **Clink 协议私有**：三通道握手、消息类型和票据格式均为逆向结果，服务端升级可能随时失效；当前已实测三通道建立、5s/30s 心跳、每批 4 条假鼠标和每批 1 个 ACK，但不代表平台永久兼容。
- **正式会话占用**：`ClickKeepAlive.exe` 会占用一条正式桌面连接，可能顶掉手动打开的官方客户端；被顶后程序自身也会退避 30 分钟。
- **guest 任务需交互会话**：静默脚本必须在云电脑的普通登录用户会话下运行；SYSTEM/服务会话没有桌面输入，注入不会生效。
- **单进程耦合**：v3.0 统一版里托盘与 Click 在同一进程，点「退出保活」会同时停止三通道；如需 24 小时无人值守，请勿退出托盘，并勾选「开机自动启动」。
- **单实例**：程序使用单实例互斥体，重复启动只会激活已有托盘；请只运行 `ClickKeepAlive.exe` 这一个程序。

## 九、v3.1 变更清单（本次修复）

| 项目 | 修复前 | 修复后 |
| --- | --- | --- |
| 滑块可拖动性 | `captchaImage` 置空后被当成“未就绪”，滑动条恒为 Disabled | 用 `captchaBmp` 作为就绪标志，滑动条/画布正常启用 |
| 拖动精度 | `TrackBar` 值域被压缩，误差可达十几像素 | 自绘 `SlideBar`，1px 拖动 = 1px 位移；滑块中心与图片像素对齐 |
| 交互方式 | 只能拖滑动条，点图坐标偏移（点缺口中心≠块左缘） | 支持在图上直接拖动/单击定位（单击以拼图块中心对齐点击处），方向键 ±1px（Shift ±10px） |
| 自动识别 | 白色描边连通域，常把背景白区误判为缺口 | 删除；改为拼图块 NCC 模板匹配（「自动对位（辅助）」），相似度低于 0.55 时明确提示手动拖 |
| 网络请求 | 拉取验证码、校验、登录都在 UI 线程同步执行，窗口假死最长 20~25s | 全部移到后台线程，界面不冻结；关闭窗口时后台结果自动丢弃 |
| 位图生命周期 | `Bitmap(Stream)` 离开 `using` 后继续绘制，偶发 GDI+ 异常；每次刷新还泄漏旧图 | 在流内克隆为独立 32bpp 位图，刷新/关闭时正确 Dispose |
| 坐标 | 固定提交 `x = clickX - 2`（依赖“拼图块左边距恰为 2px”的假设） | 提交 `x = clickX`（实测等于缺口切割位置），`y = 5` |
| 其他 | 互斥体用局部变量（可能被 GC 回收）；`Random` 跨线程共用；后台线程直接改托盘文本 | 互斥体改为静态字段并同时结束旧版 `ClickKeepAlive`/`KeepAlive`；随机数加锁；托盘文本统一回到 UI 线程更新 |
