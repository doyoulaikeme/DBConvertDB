# AI 辅助（可选）

DBConvertDB 的 AI 是**可选增强**，不配也能正常迁移：引擎本身不依赖网络，AI 只在“引擎做不到或需要人判断”的地方补位。

- 默认走**本地大模型**（Ollama），内网、医院、政务环境不需要外网。
- 也可以切换**豆包（火山方舟）**、DeepSeek、硅基流动、通义、智谱、OpenAI，或任何 OpenAI 兼容的推理服务（vLLM / LM Studio / Xinference）。
- API Key 只存在本机 `%APPDATA%\DBConvertDB\ai.json`，默认用 Windows DPAPI 加密，不会写进迁移配置，也不会写进日志。

---

## 1. 它能做什么

| 场景 | 命令 / 入口 | 产出 |
|---|---|---|
| 迁移失败后诊断 | `ai diagnose`、`plan --ai`、`migrate --ai`、GUI「诊断这次迁移」 | `ai_diagnosis_*.md`：结论、根因、处理顺序、修复 SQL、需人工确认项 |
| 跨类型对象改写 | `ai rewrite`、GUI「改写跨库对象」 | `ai_rewrite_*.sql`：逐条改写后的 `CREATE` 语句；`ai_rewrite_*.md`：改写说明 |
| 复核类型映射 | `ai mapping`、GUI「复核类型映射」 | `ai_mapping_*.json/.md`：可疑列的 `targetType` 建议 |
| 自然语言生成配置 | `ai config`、GUI「生成迁移配置」 | `ai_config_*.json`：可直接 `test` / `plan` 的配置 |
| 带上下文问答 | `ai ask`、GUI 输入框 | 终端 / 窗口内的回答 |
| 解释报错 | GUI「解释报错」 | 原因、影响范围、修复步骤 |

**不做的事**：不自动执行改写后的 SQL，不自动改你的配置文件，不猜业务语义。所有 AI 产物都落在输出目录，由人确认后再用。

---

## 2. 本地模型（推荐，默认）

### 2.1 Ollama

```powershell
# 安装：https://ollama.com/download  或 winget install Ollama.Ollama
ollama pull qwen2.5-coder:7b     # 约 4.7GB，SQL/代码方向
ollama serve                     # 一般装完会自动起服务，端口 11434
```

```powershell
DbConvert.Cli ai test            # 默认就是 Ollama + qwen2.5-coder:7b
DbConvert.Cli ai models          # 看本机已拉取的模型
```

换模型只改一处：

```powershell
DbConvert.Cli ai test --ai-model qwen2.5-coder:14b
```

### 2.2 LM Studio / vLLM / Xinference

在这类工具里开启 OpenAI 兼容服务，然后：

```powershell
DbConvert.Cli ai test --ai-provider lmstudio --ai-url http://127.0.0.1:1234/v1 --ai-model qwen2.5-coder-7b-instruct
DbConvert.Cli ai test --ai-provider vllm    --ai-url http://127.0.0.1:8000/v1 --ai-model Qwen2.5-Coder-7B-Instruct
```

### 2.3 本机跑得动哪个模型

| 显存 / 内存 | 建议模型 | 适用 |
|---|---|---|
| 8GB 内存、无独显 | `qwen2.5-coder:3b` | 短 SQL 改写、报错解释，长过程容易漏分支 |
| 6–8GB 显存 | `qwen2.5-coder:7b`（Q4） | 日常够用：视图/触发器改写、诊断 |
| 12–16GB 显存 | `qwen2.5-coder:14b`（Q4） | 几百行的存储过程更稳，推荐 |
| 24GB 以上 | `qwen2.5-coder:32b`（Q4）或 `deepseek-coder-v2:16b` | 复杂游标/异常处理、跨方言逻辑改写 |

7B 以下的模型写长过程会“少写一段分支”，所以工具是**逐对象调用**：哪个改坏了，单独重跑那个对象就行，不用整批重来。

---

## 3. 云端：豆包（火山方舟）

1. 火山引擎控制台 → 方舟 → 开通模型 → 创建**推理接入点**，拿到 `ep-xxxxxxxx`。
2. 创建 API Key。
3. 写入配置：

```powershell
DbConvert.Cli ai init --ai-provider ark --ai-model ep-2024xxxxxx --ai-key 你的APIKey
DbConvert.Cli ai test
```

也可以直接命令行临时指定，不落盘：

```powershell
DbConvert.Cli ai diagnose --config mysql2dm.json `
  --ai-provider ark --ai-model ep-2024xxxxxx --ai-key 你的APIKey
```

内网机器要用云端模型时，别忘了配代理或走公司统一网关（`--ai-url` 指到网关的 `/v1`）。

其他云端服务商同理：

| 服务商 | `provider` | 默认 BaseUrl |
|---|---|---|
| 豆包（火山方舟） | `ark` | `https://ark.cn-beijing.volces.com/api/v3` |
| DeepSeek | `deepseek` | `https://api.deepseek.com/v1` |
| 硅基流动 | `siliconflow` | `https://api.siliconflow.cn/v1` |
| 通义千问 | `dashscope` | `https://dashscope.aliyuncs.com/compatible-mode/v1` |
| 智谱 GLM | `zhipu` | `https://open.bigmodel.cn/api/paas/v4` |
| OpenAI | `openai` | `https://api.openai.com/v1` |
| 自定义 | `custom` | 自己填到 `/v1` 这一层 |

---

## 4. 配置文件

`%APPDATA%\DBConvertDB\ai.json`（`ai init` 生成）：

```json
{
  "provider": "ollama",
  "baseUrl": "http://127.0.0.1:11434",
  "apiKey": "",
  "apiKeyProtected": "AQAAANCMnd8BF...",
  "model": "qwen2.5-coder:7b",
  "temperature": 0.2,
  "maxTokens": 2048,
  "timeoutSeconds": 180,
  "stream": true,
  "systemExtra": "",
  "protectKey": true
}
```

| 字段 | 说明 |
|---|---|
| `provider` | 预设：`ollama` `lmstudio` `vllm` `ark` `deepseek` `siliconflow` `dashscope` `zhipu` `openai` `custom` |
| `baseUrl` | 留空用预设地址；OpenAI 兼容填到 `/v1`（方舟是 `/api/v3`） |
| `apiKey` | 手填明文；保存时会自动加密成 `apiKeyProtected` 并清空 |
| `model` | 模型名 / 方舟接入点 ID；留空用预设默认值 |
| `temperature` | 默认 0.2，改写 SQL 不建议调高 |
| `maxTokens` | 单次输出上限，长过程改不全时调到 4096 |
| `timeoutSeconds` | 本地小模型跑长输出容易超时，默认 180 秒 |
| `systemExtra` | 追加到系统提示词的团队规范，例如“表名统一大写、注释用中文” |
| `protectKey` | 是否用 DPAPI 加密 Key（默认 true） |

环境变量优先于文件，适合 CI / 临时机器：

```powershell
$env:DBCONVERT_AI_PROVIDER = "ark"
$env:DBCONVERT_AI_MODEL = "ep-2024xxxxxx"
$env:DBCONVERT_AI_KEY = "xxxx"
```

---

## 5. 命令行用法

```powershell
DbConvert.Cli ai init                                  # 生成/重置 ai.json
DbConvert.Cli ai test                                  # 连通性 + 模型列表
DbConvert.Cli ai models                                # 只列模型

# 诊断：不带 --report/--issues 时会先跑一次 plan 收集问题（不碰目标库）
DbConvert.Cli ai diagnose --config mysql2dm.json
DbConvert.Cli ai diagnose --config mysql2dm.json --report output\report_20261203_101010.md --issues output\issues_20261203_101010.csv

# 改写跨类型对象：默认从 plan 的“需人工”清单取，也可以直接读已有草稿
DbConvert.Cli ai rewrite --config mysql2dm.json
DbConvert.Cli ai rewrite --config mysql2dm.json --manual output\objects_manual_20261203_101010.sql --max 5

# 复核类型映射（默认取输出目录最新的 mapping_*.csv）
DbConvert.Cli ai mapping --config mysql2dm.json

# 自然语言生成配置
DbConvert.Cli ai config --q "把 192.168.1.5 的 his 库迁到达梦，只迁 patient、visit，数据量大的表按 visit_date 分片" --out output

# 带上下文的问答
DbConvert.Cli ai ask --config mysql2dm.json --q "视图 v_patient 为什么创建失败，怎么改"
```

迁移过程中顺手诊断：

```powershell
DbConvert.Cli migrate --config mysql2dm.json --ai     # 失败时自动输出 ai_diagnosis_*.md
DbConvert.Cli plan    --config mysql2dm.json --ai
```

`Ctrl+C` 可以中断正在生成的回答，已经输出的内容会保留。

---

## 6. 图形界面

主界面点 **AI 助手**（右下角），弹窗里：

1. 选服务商 → 自动填地址和默认模型；“刷新模型”从服务端拉列表。
2. 本地模型 Key 留空；云端填 Key，点“保存设置”。
3. 用五个快捷按钮，或直接在输入框提问（Enter 发送，Shift+Enter 换行）。

窗口会把**当前界面上的源库/目标库类型 + 最近一次迁移的失败表 + 对象问题清单**自动带上，不用手动粘贴。迁移结束后如果存在失败项，运行日志里会提示去点“AI 助手”。

---

## 7. 产物文件

| 文件 | 内容 |
|---|---|
| `ai_diagnosis_<时间>.md` | 诊断报告：结论 / 根因 / 处理建议 / 需人工确认 |
| `ai_rewrite_<时间>.sql` | 逐对象的改写结果，带对象名、说明、`-- TODO` |
| `ai_rewrite_<时间>.md` | 每个对象的改写说明与失败原因 |
| `ai_mapping_<时间>.json` | 类型建议数组，可直接抄进 `tables[].overrides[].targetType` |
| `ai_mapping_<时间>.md` | 同上，带说明 |
| `ai_config_<时间>.json` | 自然语言生成、已通过解析校验的迁移配置 |

---

## 8. 使用建议与限制

- **AI 产物必须先在测试库编译**。达梦/金仓的版本差异（IDENTITY、异常处理、`NEW/OLD`）靠现场验证最可靠。
- 类型映射建议只覆盖“有警告/长文本/JSON”的列，不是全量重映射；采用前建议先 `plan` 对照。
- 上下文做了裁剪（默认 8000 字符），不会把整库结构塞给模型，所以问“某张表某个字段为什么不对”时，最好把相关 `issues` 行一起贴进输入框。
- 云端模型会看到表名、列名、对象源码和报错信息。医院/政务数据敏感时**用本地模型**，或先脱敏再问。
- 本地 7B 模型改写长存储过程可能出现漏分支、函数名记错，工具已在提示词里要求不确定处标 `-- TODO`，仍需人工过一遍。