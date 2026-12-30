# AI PLC 仿真工作室

**工具 → AI PLC 仿真工作室** 在主窗口标签栏中以 `PlcAiStudioView` 页面标签打开（与 **场景** 标签并列）：由 AI Agent 根据自然语言描述生成 PLC 参数表、梯形图场景和
程序化三维数字孪生模型，在 Core 内置的确定性仿真器上运行，并按仿真轨迹驱动生成的三维模型实时联动。整个功能**不预制任何
场景**：没有内置场景库，所有节点和梯形图都来自 Agent 响应（可选的“离线演示规划器”同样会根据提示词和所选厂商配置动态
组合场景与模型）。同一套参数目录、仿真器、AI Agent 与生成模型库也通过本机回环 HTTP API 提供给第三方工具调用。

| 模块 | 代码 |
| --- | --- |
| 模型 | `Models/Plc/PlcStudioModels.cs`（厂商配置、本地场景/结果契约、模型规格、AI 设置） |
| 厂商目录 | `Services/Plc/PlcVendorCatalog.cs`（`PlcVendorCatalog`、`PlcProfileRegistry`，19 个内置配置） |
| 本地仿真器 | `Services/Plc/PlcLocalSimulator.cs`（梯形图、激励、定时器、计数器、模拟量、PID、PWM、高速计数） |
| 轨迹时间线 | `Services/Plc/PlcLocalTimeline.cs`（`PlcLocalState`、`PlcLocalTimeline`） |
| AI 协议与提供方 | `Services/Plc/PlcAgentModels.cs`、`Services/Plc/PlcAiProviders.cs`（OpenAI 兼容、Anthropic Messages、离线规划器） |
| AI Agent | `Services/Plc/PlcAgentService.cs`（`GenerateAsync`、JSON 解析、配置注册、校验、三维模型归一化） |
| 离线规划器 | `Services/Plc/PlcOfflinePlanner.cs`（按提示词解析厂商/工艺/时序，动态组合，无固定场景） |
| 模型归一化 | `Services/Plc/PlcModelSpecNormalizer.cs` |
| 三维场景构建 | `Services/Plc/PlcModelSceneBuilder.cs` |
| 会话/持久化 | `Services/Plc/PlcStudioStore.cs`、`Services/Plc/PlcAssetLibrary.cs`、`Services/Plc/PlcStudioRuntime.cs` |
| 第三方 HTTP API | `Services/Plc/PlcThirdPartyApiServer.cs` |
| 工作区页面 | `Views/PlcAiStudioView.axaml(.cs)`（`UserControl`、`IWorkspacePage`）；由 **工具 → AI PLC 仿真工作室** 作为内嵌标签页打开（`AppMenu`、`MainWindow.axaml.cs`） |
| 测试 | `PlcVendorCatalogTests`、`PlcLocalSimulatorTests`、`PlcAgentServiceTests`、`PlcModelSceneBuilderTests`、`PlcStudioStoreAndTimelineTests`、`PlcThirdPartyApiServerTests`、`PlcAiStudioWiringTests` |

## 1. 内置 PLC 厂商配置

19 个参考配置覆盖主流控制器系列，每个配置都暴露相同的 18 个通用参数（扫描周期、看门狗、数字/模拟 I/O、模拟量原始满量程、
工作/保持存储器、定时器、计数器、高速计数器、HSC 最大频率、PWM 通道/最大频率、PID 回路、串口/以太网口），并带单位、
最小值/最大值/默认值和说明。厂商专属地址通过模板渲染：

| 厂商 | 配置 ID | 地址示例 |
| --- | --- | --- |
| 西门子 Siemens | `siemens-s7-1200`、`siemens-s7-1500` | `I0.5`、`Q1.0`、`M1.1`、`DB1.DBW2` |
| 三菱 Mitsubishi Electric | `mitsubishi-fx5u`、`mitsubishi-q03udv` | `X3`、`Y8`、`D5` |
| 欧姆龙 Omron | `omron-nx102`、`omron-cj2m` | `CIO0.3`、`D5` |
| 罗克韦尔 Rockwell Automation | `allen-bradley-compactlogix`、`allen-bradley-controllogix` | `I:0/3`、`O:0/8`、`N7:5` |
| 施耐德 Schneider Electric | `schneider-modicon-m580` | `%I0.3`、`%Q1.0`、`%MW5` |
| 台达 Delta Electronics | `delta-dvp-es3` | `X3`、`Y8`、`D5` |
| 松下 Panasonic | `panasonic-fp0r` | `X3`、`DT5` |
| 倍福 Beckhoff | `beckhoff-cx5140` | `%IX0.3`、`%MW5` |
| 基恩士 Keyence | `keyence-kv8000` | `R0`、`MR10`、`DM5` |
| LS Electric | `ls-xgk` | `P3`、`K8`、`D5` |
| 汇川 Inovance | `inovance-am400` | `X3`、`Y8`、`D5` |
| 信捷 Xinje | `xinje-xd5e` | `X3`、`Y8`、`D5` |
| 永宏 Fatek | `fatek-fbs` | `X3`、`Y8`、`D5` |
| 富士电机 Fuji Electric | `fuji-micrex-sx` | `%IX0.3`、`%MW5` |
| 通用 IEC 61131-3 | `iec-generic`（兜底） | `IX0.3`、`QX1.0`、`MW5` |

这些数值是用于仿真和对比的参考默认值；AI Agent 或第三方可以为其他/更精确的 PLC 注册自定义配置（含厂商专有参数和协议）。
Agent 生成的配置来源记为 `ai`，通过 API 提交的记为 `third-party`；内置 ID 受保护，不能被覆盖。

## 2. 本地确定性仿真器

`PlcLocalSimulator` 是 `PlcLocalScenario` 的纯函数（相同输入得到完全相同的 JSON）：

- **扫描周期/时长**：`scanCycleMs`（`scenario.scanCycleMs` 或 `parameters.scanCycleMs`），`durationMs` 范围
  1..600000 ms，最多 200000 次扫描、100000 条轨迹事件。
- **地址**：规范地址 `I0..I255` 输入、`Q0..Q255` 输出、`M0..M4095` 位存储器、`D0..D1023` 数据寄存器。
- **激励事件**：`I`/`M` 上支持 `SET_BIT`、`CLEAR_BIT`、`PULSE_BIT`（需要 `durationMs`）；`D` 上支持
  `WRITE_REGISTER`（0..65535 整数）。
- **梯形图**：当所有 `conditions` 为真并且（存在 `parallel` 分支时）至少一个分支为真，该行才为真。条件可以是位触点
  （`normallyClosed`）或寄存器比较（`== != < <= > >=`）。输出支持 `COIL`、`SET`、`RESET`、`TON`（`name`、`presetMs`）、
  `TOF`（`name`、`presetMs`）、`CTU`（`name`、`preset`、可选 `resetAddress`）。
- **模拟量**：输入按 `raw / analogRawMax` 标定到 `min..max` 工程值（输出反向换算）；通道数量与 `raw` 会按压当前配置校验。
- **PID**：离散 PID + 一阶对象 + 可选纯滞后，带条件积分抗饱和；输出最终 PV/输出、最大/最小值、超调、稳态误差和采样数。
- **PWM / 高速计数**：PWM 计算周期/导通/关断时间并校验最大频率；高速计数器统计输入位上升沿并与 `preset` 比较。
- **校验**：所有结构、范围、容量（定时器/计数器/模拟量/PID/PWM/HSC）、配置和地址错误都会生成可读的
  `字段: 信息` 列表；API 在非 2xx 状态中以 `details[]` 返回。

## 3. AI Agent、模型接入设置与三维建模

- **模型提供方**：`openai`（OpenAI 兼容 `/chat/completions`：OpenAI、DeepSeek、通义千问 DashScope 兼容模式、
  Moonshot、vLLM、Ollama、LM Studio 等）、`anthropic`（`/v1/messages`）和 `offline`（内置离线演示规划器，无需联网）。
  仅使用 `HttpClient` + `System.Text.Json`，不新增 NuGet 依赖。
- **设置界面**（窗口右上角 **模型接入设置**）：可编辑提供方、Base URL、模型、温度、本次会话 API Key、第三方 API
  开关/端口/令牌，支持 **测试连接** 与 **保存并应用**，并实时显示 API 状态。设置保存在
  `%APPDATA%\VirtualPathCore\plc-studio.json`（独立于 Core 的 `settings.json`）。模型 API Key **绝不落盘**：仅保存在
  本次会话内存中，也可通过环境变量 `VIRTUALPATH_PLC_AI_KEY` 自动填充。
- **Agent 协议**：系统提示要求返回单个 JSON 对象 `{ reply, profile?, scenario, model }`。Agent 从普通文本/Markdown
  代码块中提取第一个配平 JSON，注册新的 `profile`（若提供且非内置 ID），补全默认值，调用 `PlcLocalSimulator` 校验并
  仿真，归一化三维模型，最终返回回复、提示、结果与生成资产。非法 JSON 抛出带片段说明的 `PlcAgentException`；非法
  场景/配置以 `details[]` 返回。
- **三维模型**：`model.nodes[]` 支持 `id`、`name`、`shape`（`box`、`cylinder`、`sphere`、`cone`、`torus`、`prism`、
  `tube`，以及复合程序化形状 `screen`（边框 + 内凹屏幕）、`vent`（带倾斜百叶的格栅）、`gear`（轮毂 + 轮缘 + 辐条 + 轮齿）、
  `hose`（下垂弧形软管）、`frame`（开放式机架/线槽）、`pallet`（程序化木托盘）、`button`（按钮边框 + 凸起帽盖））、
  `position`、`size`（支持 4 mm 薄片细节；最多 260 个节点）、`rotation`（`[pitch, yaw, roll]` 度）、`color`、`metallic`、`roughness`、`emissive`、
  `detail`、`visible`、可选 `bindBit`/`bindRegister` 与 `bindMode`：
  - `emissive`：位或非零寄存器切换自发光（`emissiveWhenOn` 0..6）；
  - `visible`：位为 ON / 寄存器非零时显示；
  - `spin`：寄存器时旋转角 = 数值 × `spinDegreesPerUnit`；位绑定时为 ON 期间按度/秒连续旋转。
  `PlcModelSpecNormalizer` 会修复非法值（裁剪、`cube`→`box`、`monitor`→`screen`、`louver`→`vent`、`cog`→`gear`、`cable`→`hose`、`rack`→`frame`、`skid`→`pallet` 等别名、丢弃非法绑定）并记录提示；`PlcModelSceneBuilder`
  用 `MeshBuilder` 程序化生成每个节点（自发光绑定节点 OFF 时 Albedo 降至 22% 暗色，ON 时恢复原色），并在运行时生成完整的
  **30 个部件的工业舞台**：带地砖缝与黄色安全区标线的环氧地坪、12.4 m 分块厂房墙面（工字钢立柱与底板锚栓、三扇发光玻璃工业窗、
  桥架/电缆/接线盒/垂直线管、配电箱、警示与消防标牌）、精细 T 型槽工作台（包边、橡胶垫、带 T 型槽阴影的铝型材围框、六条支腿与
  地脚、下层搁板、三个塑料料盒、三抽抽屉柜与拉手、线槽）、背景木托盘与封箱纸箱、前台黄黑防撞柱。地面 Y = -0.9，台面 Y = 0。
  节点带 `DynamicTransform` 标记，由 `PlcLocalTimeline` 驱动显隐/自发光/旋转。内置离线规划器（`PlcOfflineModelFactory`）动态组合
  细节装配：分拣单元约 249 节点 / 约 4.9 万三角面（控制柜、三色信号塔、9 滚筒输送机及轮毂/轴承座、推杆气缸细节、视觉工位、安全光幕、
  纸箱）；液位 PID 过程单元约 156 节点 / 约 4.6 万三角面（水箱、液位计、管路、阀门、压力表、带散热筋水泵电机、控制柜、报警灯）；
  红绿灯街景约 137 节点 / 约 3.3 万三角面（道路标线与斑马线、带遮阳罩的信号灯、人行灯、控制柜、小汽车、路锥）。AI 系统提示词也
  同步要求外部模型输出 60–140 个节点的完整多部件装配。
- **内嵌标签页**：工作室作为整页工作区标签由 `MainWindow` 承载，与场景编辑器及其他工具页面（节点图、虚拟相机、工业场景、PLC 场景模拟）并列：点击工具菜单会打开或激活对应标签页，顶部标签栏直接切换页面，不再弹出独立系统窗口；点击标签上的 × 关闭页面（无工具标签时自动回到场景）。切换标签会保留对话历史、生成资产、参数编辑与三维状态。
- **工作室流程**：对话面板（快捷提示、Enter 发送 / Shift+Enter 换行、生成中气泡、摘要行：厂商、场景、模型、接通输出、
  提示）；**参数与运行** 页可选择任意配置、修改时长与所有参数，按配置范围校验后重新仿真、更新资产并回放三维模型；底栏
  提供重新开始/播放暂停/拖动时间线/倍速；左键旋转、右键平移、滚轮缩放。

## 4. 第三方 HTTP API

启用 **本地 API** 时，应用启动即在回环地址启动 HTTP/1.1 JSON 服务（`127.0.0.1`，默认端口 `5188`，可配置）。使用托管
`TcpListener`（无需 URL ACL/管理员权限，不依赖 ASP.NET），每连接一个请求，32 KB 头部上限、2 MB 请求体上限，可选令牌
（`X-API-Key` 或 `Authorization: Bearer`），支持 CORS 预检，令牌按请求实时读取。`GET /api/v1/health` 返回服务、AI
提供方、配置数量与资产数量；`GET /api/v1/openapi.json` 返回 OpenAPI 3.0.3 文档。

| 方法与路径 | 说明 |
| --- | --- |
| `GET /` | 服务索引，含文档/健康检查链接 |
| `GET /api/v1/health` | 状态、AI 提供方/模型、配置数量、生成资产数量 |
| `GET /api/v1/openapi.json` | OpenAPI 文档 |
| `GET /api/v1/plc/vendors` | `{ count, vendors[] }`：全部内置与自定义/AI 配置及其参数定义 |
| `GET /api/v1/plc/vendors/{id}` | 单个配置（ID 不区分大小写） |
| `GET /api/v1/plc/vendors/{id}/parameters` | 参数定义（key、label、unit、min、max、default、description） |
| `POST /api/v1/plc/vendors` | 注册/替换自定义配置（`201`；内置 ID 返回 `409`；校验失败 `400` + `details[]`） |
| `POST /api/v1/plc/validate` | 仅校验不运行，返回 `{ valid, errors[] }` |
| `POST /api/v1/plc/simulate` | 运行本地场景，返回 `PlcLocalResult`（非法时 `400 plc_simulation_invalid` + `details[]`） |
| `POST /api/v1/ai/generate` | `{ prompt, history? }` → AI Agent 生成配置/场景/模型、运行仿真、存入并返回资产 |
| `GET /api/v1/plc/models` | `{ count, models[] }`：本次会话生成资产摘要 |
| `GET /api/v1/plc/models/{id}` | 完整生成资产（prompt、reply、scenario、result、modelSpec、profile、warnings） |

调用示例（curl / PowerShell）：

```bash
# 查询西门子 S7-1200 参数定义
curl http://127.0.0.1:5188/api/v1/plc/vendors/siemens-s7-1200/parameters

# 运行本地场景
curl -X POST http://127.0.0.1:5188/api/v1/plc/simulate \
  -H "Content-Type: application/json" \
  -d '{"name":"motor latch","vendorProfileId":"siemens-s7-1200","durationMs":500,"parameters":{"scanCycleMs":10},"events":[{"atMs":50,"kind":"PULSE_BIT","address":"I0","durationMs":100}],"rungs":[{"id":"r0","conditions":[{"address":"I1","normallyClosed":true}],"parallel":[[{"address":"I0"}],[{"address":"Q0"}]],"output":{"kind":"COIL","address":"Q0"}}]}'

# 调用已配置的 AI Agent（或离线演示规划器）生成完整模型
curl -X POST http://127.0.0.1:5188/api/v1/ai/generate \
  -H "Content-Type: application/json" \
  -d '{"prompt":"用三菱 FX5U 生成一个液位 PID 水箱控制场景，设定值 70，时长 4 秒"}'

# 配置令牌后请附加：-H "X-API-Key: <token>" 或 -H "Authorization: Bearer <token>"
```

错误结构为 `{ "error": "code", "message": "...", "details": ["..."] }`（无详情时省略 details），常见错误码：
`unauthorized`（401 + `WWW-Authenticate: Bearer`）、`plc_profile_not_found`（404）、`plc_profile_builtin`（409）、
`plc_profile_invalid`（400）、`plc_simulation_invalid`（400）、`ai_generation_failed`（422）、`ai_provider_error`（502）、
`method_not_allowed`（405 + `Allow`）、`request_timeout`（408）、`payload_too_large`（413）、`chunked_not_supported`（501）、
`internal_error`（500）。字典键保持原样，记录属性为 camelCase。通过 API 注册的自定义配置会立即对 `/simulate`、
`/ai/generate` 和界面可用；通过 API 生成的资产会出现在 `/api/v1/plc/models` 与界面共享的生成库中，反之亦然。

## 5. 设置模型（`PlcAiSettings`）

```json
{
  "providerKind": "openai",
  "baseUrl": "https://api.openai.com/v1",
  "model": "gpt-4o-mini",
  "temperature": 0.2,
  "thirdPartyApiEnabled": true,
  "thirdPartyApiPort": 5188,
  "thirdPartyApiToken": ""
}
```

`PlcAiSettings.Normalize` 会按提供方补全默认值（离线 → `offline://planner` / `offline-planner-v1`；Anthropic →
`https://api.anthropic.com` / `claude-3-5-haiku-latest`），温度裁剪到 0..2，端口裁剪到 1024..65535。

## 6. 测试

本功能新增 80 个 xUnit 测试（套件总计 **969 个测试**）：厂商目录校验/地址格式（4）、本地仿真器行为与校验矩阵（7）、
Agent/提供方/离线规划器（31，含覆盖 19 个内置配置与离线提示词的 20 个 Theory 用例）、模型归一化与场景构建（12）、
存储与时间线（4）、基于真实回环套接字的第三方 API 服务（8）、工作室接线与本地化（4）。构建保持 0 警告 / 0 错误。
