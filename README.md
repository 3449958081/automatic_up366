# 天学网答案提取

读取本机「天学网学生端」（up366）落盘的课程数据，解密题目与官方答案并建立本地题库；另可通过 Chrome DevTools Protocol 直连客户端页面，在客户端允许作答时按题选择。

.NET 8 / WinForms + WebView2 / 自包含 win-x64。

> 仅用于个人学习与复习。题库内容版权归天学网及其内容提供方所有，请勿传播或用于商业用途。

---

## 1. 运行条件

| 项 | 要求 |
|---|---|
| 系统 | Windows 10/11 x64 |
| 运行时 | 自包含 .NET 8，目标机无需安装 SDK／运行时 |
| 界面 | Microsoft Edge WebView2 Runtime（Win11 自带；Win10 一般随 Edge 已装） |
| 权限 | 管理员。客户端以管理员运行，同权限才能向它投递点击；程序启动时自提权 |
| OCR | 安装包内含 `tesseract\` 与 `chi_sim` / `eng` 语言包 |
| 客户端 | 需已安装并能登录；未检测到时可自动下载官方安装包 |

安装：运行 `天学网答案提取_Setup_v<版本>.exe`（Inno Setup，`PrivilegesRequired=admin`）。默认装到 `%ProgramFiles%\天学网答案提取`，程序目录只读，运行数据全部落 `%LOCALAPPDATA%\TxwExtract`。

界面五个页签：`对答案` / `自动作答` / `课程库` / `作文报告` / `设置`（密钥管理、下载接管在此）。

页签之外的几处常驻交互：

| 位置 | 行为 |
|---|---|
| 课程库 · 表头勾选框 | 一次勾选/取消当前所有「可提取」的课程 |
| 课程库 · 设为基线 | 把当前扫描到的课程记为「已有的」，之后新下载的课标「新」，便于只提取这次要做的 |
| 课程库 · 自动发现新课程 | 开关打开后由**主程序**每 12 秒在后台扫描数据目录；发现新到/更新的课程就主动推事件给界面，界面再取一次数据并把可提取的新课勾上。界面不持有定时器。默认关，开关偏好记在 `config.json`，重启自动恢复 |
| 导出完成 | 右下角出现落点卡片：文件名 + 打开文件夹 / 复制路径 / 知道了，20 秒后自动收起 |
| 设置 · 抓取答案 | 「查看抓到的答案」按「本轮实时 / 已并入题库」两块列出；「诊断日志」为接管日志 |

---

## 2. 架构与数据流

```
up366 学生端
  │ 下载课程 / 打开试卷
  ▼
本机数据目录  resources/  flipbooks/
  │ .u3enc（AES-CBC）  .u3c（AES-GCM）  .u3e/.u3a（asar codec）
  ▼
CryptoService 解密 ──▶ ScanService 扫描 ──▶ BankService 题库（JSON 索引）
                                                │
                ┌───────────────────────────────┼───────────────────────────────┐
                ▼                               ▼                               ▼
         Matcher 文本匹配               DomEngine（CDP 直连）             导出 JSON / HTML
      （搜题、自动作答取答案）          读 DOM、判冻结、投递点击           （结构化 / 可打印）
```

解密、匹配、OCR、作答均在本机完成；程序不把题库或作答数据上传到外部服务。仅有的对外网络行为是「自动下载客户端安装包」和「下载接管时按客户端原请求转发到真实 CDN」。

---

## 3. 加密与数据格式

| 格式 | 算法 / 布局 | 密钥来源 |
|---|---|---|
| `.u3enc` V1 | AES-128-CBC，`[16B IV][密文]`，无魔数头 | 内置常量 `QJBNiBmV55PDrewyne3GsA==` |
| `.u3enc` V2 | AES-128-CBC，`[12B 魔数][32B 完整性哈希][16B IV@44][密文@60]` | 内置常量 `dv8UqXZbadxSEllGtpOlKQ==` |
| `.u3c` / 内容资源 | AES-128-GCM（12B IV + 16B TAG） | 不写入文件：由同目录（或祖先目录）`indexes.css.u3enc` 解出 `{extTime, config}`，再经 `decryptEdk` 推导内容密钥 |
| `.u3e` / `.u3a` | 客户端原生 asar codec，头 `55 33 45 46` = `U3EF` | 编译进 exe；JS 层无密钥，需借客户端原生解码器（`U3eDumper`） |

几个已核对的细节：

- V1/V2 是两把不同的密钥，混用必然 `bad decrypt`。
- V2 的 IV 在偏移 **44**（12B 魔数 + 32B 哈希之后），不是 12；当成 12 会表现为「首块乱码、余下正常」的假象。
- 字符串混淆为 `xD(hex, e=90)`：hex 逐字节异或 90。
- 密钥获取四级：内置常量 → `keys.json` → 客户端文件静态抽取（`ClientKeyScanner`）→ 客户端进程内存扫描（`KeyFinder`）。`KeyRepair` 把「导出 → 抽取 → 样本试解 → 写入」串为一条命令。

---

## 4. 作答引擎

两套实现，判据都取客户端自身状态，不靠像素或计时推测。

### 4.1 DOM 直连（CDP）

- 客户端必须以 `--remote-debugging-port-u3=9222` 启动（客户端源码级改名开关）。工具按该参数拉起客户端，或由用户以调试模式启动。
- 经 CDP 读取 DOM：题干、选项、真实选项字母 `u3-opt-id`（显示字母 `u3-opt-mark` 可被打乱）、页面内嵌参考答案。
- **作答前提**：题目容器不带 `u3-disable`（客户端的冻结标记，`pointer-events:none`）。容器处于冻结态时跳过，不强行点击——冻结期客户端不记账，强点只会得到「看着选中、实际未答」。
- **防误答**：只处理与当前视口相交的容器（flipbook 的常驻题会被 transform 推离屏）；结构签名连续两轮一致才动手；单轮有题数上限并加随机间隔。
- **推进翻页**：只在客户端自身允许时点「下一页」——提交型页（`window.pageData.submit`）或练习模式（`pageConfig.isPractise`）；其余情况等客户端自己推进，不自行放宽条件。

### 4.2 OCR（兜底）

- 截屏 + Tesseract（`chi_sim` / `eng`）识别，按像素坐标模拟点击。
- 依赖窗口位置与 100% 缩放；选项顺序打乱时按文本匹配，命中率低于 DOM。
- 轮询间隔默认 20s（截图 + 识别本身耗时）；DOM 默认 1s（一轮毫秒级）。两者独立配置。

### 4.3 答案来源优先级

```
本次下载接管抓到的实时答案（内存）
        │ 命中即止，不回退
        ▼ 未命中
页面内嵌官方答案 → 本地题库匹配
```

实时答案优先是刻意设计：同一题干在不同课程、不同重做轮次里答案可能不同（选项文本相同、只有听力原文不同），用旧答案会答错，甚至一次点两个选项。实时答案仅在「停止自动回答 / 停止接管 / 关闭软件」时并入题库。

### 4.4 答案匹配

按题干与选项内容匹配，不按位置；选项显示顺序被打乱也能命中。置信度分 `high` / `mid` / `low` 三档，只有 ≥ 用户设定档位的匹配才会被点击或采纳。日志记录每次点击的置信度与依据。

### 4.5 拟人化（Beta，默认关闭）

设置页「拟人化与环境自检」可调四档强度（关 / 轻 / 常规 / 高），另有「模拟改选项」「模拟回看」两个开关和一个「错误率」百分比。

**强度与错误率在「自动作答」页也能直接调**——不必为改一个开关专门跑到设置页。两处改的是同一份配置。

**它只改变「怎么点」，不改变「答不答」** —— 能否作答仍只看客户端的 `u3-disable`，答没答仍只看 `u3-selected` / `is-checked`。强度档位影响：瞄准前的停顿时长、鼠标落点抖动、点击后是否甩开鼠标、思考延迟分布、滚轮分段节奏、键入速度。

- 模拟改选项：先点一个干扰项、再改回正确答案，只作用于高置信题。默认关——它会先产生一个真实错误答案，第二次点击万一没生效就留下了错项。
- 模拟回看：每页最多一次，向上滚一点再回到原位。默认开。
- 错误率：故意答错的概率，**默认 0 = 满分**。只在高置信题上按每题概率生效；答案键题（页面内嵌的权威答案）不参与，不会连错一片。

开启后每页作答明显变慢（每页多出数秒到十几秒），且仍在改进中，建议先小范围试。

### 4.6 音频同步作答（拟人开启时）

带听力的课程页，若页面提供音频播放器，会先探测总时长，再按题目数量把时长均分，第 i 题在第 i 段快结束时作答。偏移量取正态分布，硬截断在 ±10% 段长内。

**只有一道题时特殊处理**：目标点直接钉在音频结束时刻，不加偏移，即听完再答。

### 4.7 环境自检（只读）

设置页可跑一次只读体检，检查六个面：调试端口监听地址（9222 页面 CDP / 9229 主进程 inspect）、客户端命令行是否带调试开关、客户端模块注入痕迹、工具自身特征（进程 / 窗口 / 数据目录 / 互斥量 / 卸载表）、页面侧指纹（`navigator.webdriver` / 焦点 / 遗留全局变量）、作答节奏是否过于整齐。

结论分三档：`high`（可直接被检测）/ `mid`（可能引起注意）/ `info`（现状说明）。同页提供「清理日志」，只删本工具自己的日志文件（`session*.log` / `bridge.log` / `startup_state.txt`）。

---

## 5. 下载接管（抓题库）

不注册系统代理，不修改客户端任何文件。

- 在 `drivers\etc\hosts` 写入带标记的临时块（`# TXW-MC-BEGIN` / `# TXW-MC-END`），把 `fs-v2.up366.cn`、`cdn-ws.up366.cn`、`words-v2-api.up366.cn`、`wordsbtl-api.up366.cn` 指向 `127.0.0.1`。
- 本地起 443 HTTPS（另有 80 明文通道），用自签 CA 现签叶子证书；客户端实测信任该 CA、无证书固定。
- 客户端照常下载 → 流量进入本地服务 → 抓取明文 `Pc.zip` 解析答案入库。词书接口在转发真实服务器的同时抓响应，解析「单词↔释义」入 PK 词库。
- 进程访问真实 CDN 时走启动时记录的真实 IP，绕开本机 hosts。
- 停止、退出、下次启动都会删除标记块还原。标记块内带进程属主令牌，用于区分本进程与上次异常退出的残留。

抓到的答案落 `minicloud\answers.json`；停止自动回答/接管/关软件时并入题库。

---

## 6. 报告提取

作文批改报告是远端页面，试用账号会被套一层 CSS 遮罩（马赛克 + 禁点击），但正文仍在 DOM。工具只在运行时摘遮罩、展开折叠区，导出 `.txt` 与自包含 `.html`（分数、批注、原文）。不写客户端文件，关闭页面即恢复。

---

## 7. 代码结构

```
src/
  Program.cs               入口、单实例互斥、UAC 自提权、CLI
  Core/
    CryptoService.cs       .u3enc/.u3c 解密、密钥环、格式判定
    U3eDumper.cs           .u3e/.u3a 原生解码器桥
    ClientKeyScanner.cs    客户端文件静态密钥抽取
    KeyFinder.cs           客户端进程内存密钥扫描
    KeyRepair.cs           一键密钥修复
    ScanService.cs         扫描客户端数据目录
    BankService.cs         题库构建、索引、查询
    Matcher.cs             题干/选项匹配与置信度
    DomEngine.cs           CDP 直连作答
    HumanBehavior.cs       拟人化行为（鼠标轨迹 / 停顿 / 回看 / 逐字键入）
    EnvAudit.cs            环境自检（只读六面体检 + 只删自己的日志）
    CdpClient.cs           CDP 传输
    AutoEngine.cs          OCR 作答循环
    OcrService.cs          Tesseract 封装
    MiniCloudService.cs    hosts + 本地 TLS 下载接管
    WordBank.cs            PK 词库
    ReportExtractor.cs     作文报告提取
    ClientService.cs       客户端定位、启动、配置读取
    AppConfig.cs           配置与路径
    CourseWatchService.cs  课程目录变更监视（后端定时扫描 + 主动推事件）
    LogFiles.cs            日志（内存缓冲 + 截尾落盘）
    RouteRegistry.cs       /api 路由注册
  UI/
    MainForm.cs            主窗体 + BuildRouteTable()
    UiBridge.cs            前端调用实现
    SplashForm.cs          启动画面
web/index.html             WebView2 界面（postMessage 请求-响应）
installer.iss              Inno Setup 打包脚本
```

前后端接口集中登记在 `MainForm.BuildRouteTable()`（当前 47 条）。新增接口需同时改三处：路由表、`UiBridge` 实现、前端 `api()` 调用（走 WebView2 `postMessage` 请求-响应，没有 `fetch` 白名单）；漏字段不会报错，而是让后端读到默认值静默走默认分支。`_research/audit.py` 会交叉核对前端 `api()` 路径、后端路由与参数字段，跑 `--selftest` 可验证该判据本身没有假绿。

课程目录监视是**后端职责**：`CourseWatchService` 自持一份「开启时的课程快照」，按课程 id + 目录 mtime 判定新到/更新，经 `MainForm.OnCourseWatchChanged` 用 `PostWebMessageAsString` 推 `scan-changed`。前端只订阅、重取数据，不定时、不比对时间。它和 `ScanService.IsNew`（相对用户手动「设为基线」）语义不同，不要混用。目录暂时读不到时保留旧快照跳过本轮，避免恢复后把全部课程误报成新到。

---

## 8. 构建

```bash
# .NET 8 SDK；开发机 SDK 在用户级目录时设 DOTNET_ROOT
dotnet build -c Release -t:Rebuild
dotnet publish -c Release -r win-x64 --self-contained true -o publish
ISCC.exe installer.iss
```

三点注意：

1. **必须 `-t:Rebuild`**。增量构建可能不重写 apphost 的版本资源，Inno Setup 读不到版本号会直接失败。
2. `publish\` **不含** `tesseract\`；安装包由 `installer.iss` 单独打包仓库内 `tesseract\`。直接运行 `publish\` 里的 exe 会 OCR 失败。
3. `web/index.html` 运行时优先读外置文件，缺省回退嵌入资源，改界面不必重编译。

---

## 9. 配置

`%LOCALAPPDATA%\TxwExtract\config.json`：

```json
{
  "minConf": "mid",
  "intervalMs": 20000,
  "intervalMsDom": 1000,
  "clientExe": "D:\\Up366StudentFiles\\up366.exe",
  "scanDir": "",
  "exportDir": "",
  "firstRunDone": false,
  "watchEnabled": false,
  "humanLevel": 0,
  "humanRevise": false,
  "humanReview": true,
  "errorRate": 0
}
```

| 字段 | 说明 |
|---|---|
| `minConf` | 最低置信度：`high` / `mid` / `low` |
| `intervalMs` | OCR 轮询间隔（毫秒） |
| `intervalMsDom` | DOM 轮询间隔（毫秒），下限 800 |
| `clientExe` | 客户端 exe 完整路径，路径的唯一记录处 |
| `scanDir` | 客户端数据目录，留空从客户端配置推导 |
| `exportDir` | 导出目录，留空用 `Downloads\TxwExtract` |
| `firstRunDone` | 首次启动须知是否已确认 |
| `watchEnabled` | 课程目录后台监视开关；为 true 时启动自动恢复（目录取 `scanDir`） |
| `humanLevel` | 拟人化强度：`0` 关 / `1` 轻 / `2` 常规 / `3` 高。**默认 0（关）** |
| `humanRevise` | 是否模拟改选项，默认 `false`（关） |
| `humanReview` | 是否模拟回看，默认 `true`（开） |
| `errorRate` | 故意答错概率（0–100），**默认 0 = 满分** |

读取时会校验路径可用性：不存在的盘符/无权限目录回退默认；界面写入不可写目录会被拒绝而不是存进去。

---

## 10. CLI 自测

| 开关 | 用途 |
|---|---|
| `--banktest` | 用真实客户端数据建库并打印统计 |
| `--keyscan [all]` | 解密链路自检 |
| `--keyrepair` | 一键解密客户端并提取密钥（结果写 `keyrepair.json`） |
| `--keyhunt` | 扫客户端进程内存找新密钥 |
| `--u3edump <mode>` | 导出 `.u3e` / `.u3a` 容器内部条目 |
| `--mctest` | 接管闭环自测（临时文件代替系统 hosts，无需管理员） |
| `--mcselftest [id]` | 接管端到端自测，走真实下载链路 |
| `--mcparse <file>` | 解析一个下载包并打印结果 |
| `--cdptest [port]` | CDP 连通性：枚举页面目标 → 连接 → 读帧树 → ping |
| `--pkcheck <题面> <选项...>` | 单词 PK 匹配自检 |
| `--certcheck [renew]` | 运行环境依赖项期限体检 |
| `--certtest [port]` | 起临时 TLS 服务验证链路（60 秒） |
| `--dpiinfo` | 打印 DPI 口径，排查点击偏移 |

改代码后先跑审计：

```bash
python _research/audit.py            # 路由三登记一致性、参数透传、兜底路径、版本资源
python _research/audit.py --selftest # 路由判据可证伪性：真 PASS / 注入旧写法报警 / 还原复 PASS
python _research/healthcheck.py      # 接管/下载链路体检；可加 --live <下载ID> 真发一次请求
```

课程目录监视的行为探针（链入仓库真实 `CourseWatchService.cs`，走真实定时器，约 40 秒）：

```bash
dotnet build _research/_watch_probe/WatchProbe.csproj -c Release
dotnet _research/_watch_probe/bin/Release/net8.0/WatchProbe.dll
python _research/_watch_probe/selftest.py   # 判据自检：真 PASS / 去掉防护必须报警 / 还原复 PASS
```

---

## 11. 运行数据

程序本体只读，数据在 `%LOCALAPPDATA%\TxwExtract\`：

```
config.json            偏好设置
theme.txt              前端主题（light/dark/system，供开屏动画取色）
keys.json              自定义密钥
official-bank.json     官方答案快照（防客户端清缓存导致题库缩水）
installer\             自动下载的客户端安装包（装完可清）
auto\                  内部工作目录
minicloud\
  answers.json         接管抓到的答案
  capture\             抓包原始数据
logs\session.log       本次运行流水（每次启动重建，4MB 截尾）
keyrepair.json         密钥修复结果
```

导出默认落 `%USERPROFILE%\Downloads\TxwExtract\`，可在扫描页修改。卸载不删上述内容，需手动清理。

---

## 12. 边界与非目标

- **不修改客户端任何文件**（含配置）。只读、只解密。
- **不注册系统代理**。抓包只用 hosts 标记块，停止/退出/下次启动还原。
- **不改系统设置**。
- **单实例运行**（全局互斥量）。
- 不处理服务端鉴权，不伪造成绩；只在本机读取已落盘数据。
- 发版前整包备份；部署后逐文件比对——被占用文件会被静默跳过，造成「新前端 + 旧 DLL」混合态。

---

## 许可

见 [LICENSE](LICENSE)。
