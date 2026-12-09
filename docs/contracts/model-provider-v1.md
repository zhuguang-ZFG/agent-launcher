# Model Provider v1 流式契约

状态：S01 协议核心已实现并由本地 HTTP 夹具验证；**未连接真实供应商账号、未验证真实模型路由或计费**。本文件固定当前四个窄适配器的请求/事件映射，配置存储、探测、身份账本和 `services-S01` 门禁仍待交付。

## 1. 公共边界

`packages/contracts/src/models.ts` 定义规范请求与事件：

- 请求：`model`、`messages`、`tools`、`parameters`。
- 事件：`text-delta`、`tool-call`、`usage`、`terminal`。
- `terminal.reason` 只允许 `stop | tool-calls | length | content-filter | incomplete | error | cancelled`；`rawReason` 保留协议原值，未知值不得降级成成功。
- `ModelCapabilities` 必须在发送前声明 `text/imageInput/tools/parallelToolCalls/streaming`。`unverified` 与 `unsupported` 均拒绝发送。
- 每个适配器构造时必须携带能力记录；`assertCapabilities` 在 HTTP 请求前执行。

## 2. 请求映射

| 契约字段 | OpenAI Chat | OpenAI Responses | Anthropic Messages | Gemini `streamGenerateContent` |
|---|---|---|---|---|
| 系统消息 | `messages[role=system]` | `instructions` | 顶层 `system` | `systemInstruction` |
| 用户文本 | `content` | `input[input_text]` | `content[text]` | `contents[].parts[text]` |
| 图像 | `image_url` data URL | `input_image` data URL | `image/base64` | `inlineData` |
| 工具声明 | `tools[function]` | `tools[function]` | `tools[input_schema]` | `tools[functionDeclarations]` |
| 工具调用回送 | assistant `tool_calls` + `tool` 消息 | `function_call` + `function_call_output` | `tool_use` + `tool_result` | `functionCall` + `functionResponse` |
| 温度/`top_p`/`top_k` | `temperature`/`top_p`；`top_k` 不支持 | `temperature`/`top_p`；`top_k` 不支持 | 三者均映射 | 三者均映射 |
| `maxOutputTokens` | `max_tokens` | `max_output_tokens` | 必填 `max_tokens` | `generationConfig.maxOutputTokens` |
| `seed` | `seed` | `seed` | 不支持 | `generationConfig.seed` |
| `parallelToolCalls` | `parallel_tool_calls` | `parallel_tool_calls` | 不支持 | 不支持 |

协议不能表达的显式参数在发送前返回 `UnsupportedRequestError`，不静默删除或转换成另一字段。Anthropic 必须显式给出 `maxOutputTokens`；Gemini 工具结果必须带工具名。

端点由调用方提供完整 URL。Gemini 适配器在缺少 `alt` 参数时追加 `alt=sse`。

认证头：

- OpenAI 两种协议：`Authorization: Bearer <key>`。
- Anthropic：`x-api-key` 与 `anthropic-version: 2023-06-01`。
- Gemini：`x-goog-api-key`。

密钥只进入请求头，不进入事件、错误文本或测试输出。

## 3. 流事件映射

### OpenAI Chat Completions

- `choices[0].delta.content` → `text-delta`。
- `choices[0].delta.tool_calls[index]` 的 `id/function.name/function.arguments` 累积；参数可跨多个事件与 UTF-8 码点。
- `choices[0].finish_reason` 记录终态；usage-only 块的 `choices: []` 仍读取 `usage`。
- 必须以 `data: [DONE]` 结束；EOF 未收到 `[DONE]` 为 `ProviderInterrupted`。
- `finish_reason=tool_calls` 且工具完整时才发布 `tool-call`；`stop` 携带工具视为协议错误。

### OpenAI Responses

- `response.output_text.delta.delta` → `text-delta`。
- `response.output_item.added` 的 `function_call` 记录 `call_id/name`；`response.function_call_arguments.delta` 累积参数；`done` 或 `response.completed.response.output` 提供完整参数。
- `response.completed` 且 `status=completed` 才发布工具；存在工具时终态为 `tool-calls`，否则 `stop`。
- `response.incomplete`/`response.failed`/`error` 不发布工具。

### Anthropic Messages

- `content_block_delta.text_delta` → `text-delta`。
- `content_block_start` 的 `tool_use` 记录 `id/name`；`input_json_delta.partial_json` 累积；`message_delta.delta.stop_reason` 记录终态；`message_stop` 收尾。
- `message_start.message.usage.input_tokens` 与 `message_delta.usage.output_tokens` 组成 usage；任一未知则不输出 usage，不补零。
- `stop_reason=tool_use` 且工具完整时发布工具；`end_turn` 携带工具视为协议错误；`max_tokens` 保留正文与 `length` 终态，但丢弃不可执行工具候选。

### Gemini

- `candidates[0].content.parts[].text` → `text-delta`。
- `parts[].functionCall` 每个调用生成 `gemini-call-N` 本地 ID；Gemini 线上没有调用 ID，后续按 `name` 回送 `functionResponse`。
- `finishReason=STOP` 且有工具 → `tool-calls`；无工具 → `stop`。`MAX_TOKENS` → `length`；安全类原因 → `content-filter`；未知值 → `error`。
- `usageMetadata` 仅在 input/output/total 均可确定时输出。
- EOF 缺少 `finishReason` 为 `ProviderInterrupted`。

## 4. 工具准入不变量

1. 参数增量只进入内部累加器，绝不边解析边执行。
2. 只有正常终态（`stop`/`tool-calls` 中协议允许者）且所有工具参数完整 JSON 对象时才发布 `tool-call`。
3. 任一个工具缺失 ID/name、重复 ID、参数截断或非对象，整轮不发布任何工具；已收到的正文保留。
4. `length`/`content-filter`/`incomplete`/`error` 终态即使已有完整候选，也不发布工具。
5. 取消或断流不自动重发、不换账号、不补零 usage；调用方仍持已有正文与原始终态证据。

## 5. 错误与取消

- HTTP 非 2xx：`ProviderHttpError(status)`；401/429 不自动重试。
- SSE 错误事件、坏 JSON、非法字段：`ProviderProtocolError`。
- 请求前取消/断流/EOF：`ProviderInterrupted`。
- 网络失败：`ProviderError(code=interrupted)`；请求是否已到达由上层账本判定，不由适配器猜测。
- `AbortSignal` 贯穿 fetch 与响应体读取；取消后不再产生工具或 usage。

## 6. 已知限制

- 仅 SSE；Gemini 非 SSE JSON 数组响应未实现。
- 未实现 probe、配置发布、能力证据持久化、`ModelRequestLink`/Journal 子操作和预算结算。
- Gemini 的本地工具 ID 只用于本进程事件关联，不是供应商身份。
- 本地夹具证明协议映射与失败边界，不证明真实供应商字段版本、模型能力、计费或路由。

## 7. 依据

- OpenAI Chat streaming API：<https://platform.openai.com/docs/api-reference/chat-streaming>
- OpenAI Responses streaming：<https://platform.openai.com/docs/api-reference/responses-streaming>
- Anthropic Messages streaming：<https://docs.anthropic.com/en/api/messages-streaming>
- Gemini `streamGenerateContent`：<https://ai.google.dev/api/generate-content#method:-models.streamgeneratecontent>
- S01 任务与场景：`docs/superpowers/plans/2026-12-05-flash-services-release.md` §S01。

访问日期：2026-12-09。实现以本仓库夹具与类型检查为准；真实供应商响应差异须在 S01 探针阶段补证，不能由本文件推断为已通过。
