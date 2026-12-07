# Crucible .NET Server Port - Plan (M4)

A native **C# / .NET 10** replacement for the Python OpenAI-compatible server
(`server/`), running on **Windows** and driving the Windows engine
(`build\crucible.exe`) over its existing stdio NDJSON protocol. This is milestone
**M4** of the Windows port; the engine-side work is in [`PORT_WINDOWS.md`](PORT_WINDOWS.md).

The Python server is ~11.3k LOC across 56 files (plus ~22k LOC of tests). This port
reimplements its behavior in .NET; it does **not** wrap or embed Python.

---

## 1. Decisions (locked)

| Area | Decision |
|---|---|
| Runtime | **.NET 10** (`net10.0`, C# 14), ASP.NET Core 10 / Kestrel |
| Motivation | **Performance** (HTTP concurrency, JSON, scheduler loop - see sec.3) |
| Scope | **Full** feature set, **phased** (Phase 1 then Phase 2, sec.7) |
| Model family | **Qwen only** (Hy4-flash branches dropped) |
| Tokenizer | **`Tokenizers.DotNet`** (Rust-backed; loads `tokenizer.json` directly -> exact ID parity) |
| Chat templates | **Own Jinja2-subset engine** (`Server.Templates.Jinja`) |
| Vision | **Magick.NET** (`Magick.NET-Q16-x64`) |
| Publish | **Framework-dependent** (`--self-contained false`), Windows service |
| Validation | **None** (no parity oracle, no perf target) - see sec.3 |

---

## 2. What the server does today (reference behavior)

- **Transport to engine:** spawns `crucible serve <ckpt> --ctx N ...` as a child process
  and speaks **newline-delimited JSON over the child's stdin/stdout** (`server/backend.py`).
  `stderr` is a log only. Image pixels go through private temp files, not the pipe.
- **Two dialects on the same pipes:**
  - *Serial* (`EngineBackend`): one request = one JSON line; engine streams `token`
    events then a terminal `done`/`error`. One request at a time, no cancel.
  - *Batch* (`BatchedEngineBackend`): op-based - `open`, `prefill`, `step`,
    `verify_step`, `spec_step`, `stage`, `ping`, `close` - tagged with a numeric
    `request_id`; up to 8 concurrent streams, cancellation, backpressure, disk
    staging, idle keep-alive ping.
- **Startup handshake:** engine emits a `ready` event (`context`, `model`
  {arch,vocab,eos,layers,hidden}, `line_bytes`, capability flags `constraint`/`ping`/
  `cache_tail`/`state_disk`/`stage_job`/ablation). `admission_refused` aborts startup.
- **API surface:** OpenAI `/v1/chat/completions`, `/v1/completions`, `/v1/responses`,
  `/v1/models`, tokenize/count; Anthropic `/v1/messages`; SSE streaming; tools;
  structured output; thinking/reasoning split; vision; session replay / state-disk.
- **Heavy dependencies:** HuggingFace `tokenizers` (Rust), `jinja2` (chat templates),
  `PIL` (vision). These are the parts that need real .NET substitutes.

---

## 3. Reality-check caveats (conscious trade-offs)

- **Performance is narrow.** GPU decode of the ~107 GB model dominates end-to-end
  latency; a C# rewrite does **not** raise tokens/sec. The real wins are HTTP
  concurrency (Python is thread-per-connection + GIL; Kestrel is async/IOCP), JSON
  (`System.Text.Json` far faster than `json`), and the batch scheduler loop (Python does
  ~8 ms JSON round-trips per poll under the GIL). Single-stream decode speed is unchanged.
- **Tokenizer ID parity is mandatory**, not optional. The engine consumes **token IDs**
  and asserts special-token IDs; if `Microsoft.ML.Tokenizers` yields different IDs than
  HF `tokenizers`, output is garbage. This must match exactly regardless of the
  "good-enough" bar. Note: ML.Tokenizers is managed while HF `tokenizers` is Rust, so
  tokenization CPU can *increase*.
- **Jinja engine is a real subproject.** No production Jinja2-compatible C# engine
  exists (Scriban/Fluid are different languages). We build the subset HF templates use.
- **No validation** means tokenizer / template / structured-grammar divergence will
  surface only in production, not CI. A quick manual spot-check at M4.0 is strongly
  advised even though no harness is required.

---

## 4. Architecture - solution `Crucible.Server`

| Project | Replaces (Python) | Responsibility |
|---|---|---|
| `Server.Http` | `http.py`, `api.py`, `response.py`, `messages_api.py`, `responses_api.py`, `anthropic.py`, `output_sink.py` | ASP.NET Core minimal APIs + SSE; request parsing, response building, streaming deltas |
| `Server.Engine` | `backend.py`, `batch_backend.py`, `batch_scheduler.py` | `Process` host + NDJSON; serial + batch `op` dialects; ready handshake; ping/watchdog; backpressure; cancel; think-cap continuation |
| `Server.Tokens` | `tokenization.py`, `content_tokens.py` | ML.Tokenizers adapter; encode/decode; incremental UTF-8-safe decoder; special-token-aware content |
| `Server.Templates.Jinja` | `template.py` | Jinja2-subset interpreter + `tojson`/`raise_exception` |
| `Server.Structured` | `structured.py`, `format_grammar.py`, `pattern_grammar.py`, `schema_exact.py`, `responses_strict.py`, `schema_limits.py`, `grammar_limits.py` | `response_format`/`json_schema`/`structural_tag` -> engine constraint spec + limits |
| `Server.Tools` | `tool_*.py` | schema, call parse/stream, invoke, output, tail |
| `Server.Thinking` | `thinking.py`, `think_budget.py` | reasoning split, think budget |
| `Server.Vision` | `vision.py`, `pixel_files.py` | Magick.NET decode -> raw RGB + offsets/digests + pixel temp files (Phase 2) |
| `Server.Model` | `hy4_format.py` (Qwen path), `api.py` STOP_IDS, `metrics.py` MARKERS | Qwen special IDs, stop IDs, token-class markers |
| `Server.Observability` | `metrics.py`, `timings.py`, `draft_*.py`, `leak_canary.py` | `crucible_turn`/`decode`/`error` log lines; `fcntl` -> `FileStream`/no-op |
| `Server.Hosting` | `__main__.py`, `api_key.py`, `hosts.py`, `sd_notify.py`, `memory_fit.py`, `rope.py`, `update_check.py` | CLI/config, API keys, host allow-list, watchdog, Windows service |

> **As built so far:** six projects exist - `Server.Http`, `Server.Engine`, `Server.Model`,
> `Server.Tokens`, `Server.Templates.Jinja`, `Server.Thinking`. The tool modules planned for
> `Server.Tools` landed in **`Server.Model`** instead (they are pure validation/parsing over the
> request's `object?` convention, with no HTTP or engine dependency), and `Server.Structured`,
> `Server.Vision`, `Server.Observability` and `Server.Hosting` are not started.

### .NET 10 stack and primitives
- `Microsoft.NET.Sdk.Web` host; class libraries for the rest.
- Kestrel (async, IOCP) for HTTP/SSE; SSE via direct `HttpContext.Response` body writes
  with `PipeWriter` / pooled buffers.
- `System.Text.Json` with **source-generated** serializers.
- `System.Diagnostics.Process` + `BaseStream` async readers; `System.IO.Pipelines` for
  NDJSON framing; `System.Threading.Channels` for per-job queues / backpressure.
- Windows service: `Microsoft.Extensions.Hosting` +
  `Microsoft.Extensions.Hosting.WindowsServices`; systemd `sd_notify` -> `/health`
  endpoint + `IHostApplicationLifetime`.

### Packages
- `Tokenizers.DotNet` + `Tokenizers.DotNet.runtime.win-x64` (tokenizer; Rust-backed, exact parity)
- `Magick.NET-Q16-x64` (vision, Phase 2)
- Jinja: none (own engine)

---

## 5. Engine protocol contract (`Server.Engine` must implement)

- **Launch:** `crucible serve <ckpt> --ctx N [--conversation-cache-mib M] [--prefill P] <opts>`
  with a **filtered environment**: only the `ENGINE_KEEP_SWITCHES` allow-list of
  `CRUCIBLE_*` names; drop `CRUCIBLE_ALLOWED_HOSTS`, server-only vars, and service
  (`sd_notify`) names.
- **Ready handshake:** validate `context == ctx`; `model` fields (and `eos` in `stop_ids`);
  `line_bytes` within `[1024, 1<<30]`; read capability flags (`constraint`, `ping`,
  `cache_tail`, `state_disk`, `stage_job`, ablation). `admission_refused` -> abort.
- **Framing:** one JSON object per line; enforce `line_bytes` before send; reader caps
  serial events at 64 KiB.
- **Serial:** write job line (`ids`, `max_tokens`, `spec`, `stop_ids`, sampling,
  penalties, policy, optional `constraint`/`images`); read `token` ... `done`/`error`;
  deliver to a per-job bounded queue with output backpressure (30 s timeout).
- **Batch:** `open`/`prefill`/`step`/`verify_step`/`spec_step`/`stage`/`ping`/`close`
  with numeric `request_id`; scheduler picks up to 8 streams; disk `stage` polling; idle
  `ping`; think-cap pause; `output_timeout`.
- **Close:** close stdin, wait a flush window (state-disk engines ~85 s), then
  terminate/kill.

---

## 6. The two hard components

### 6.1 Tokenizer (`Server.Tokens`)
Backend: **`Tokenizers.DotNet`** (+ `Tokenizers.DotNet.runtime.win-x64`) - a P/Invoke wrapper
around the *same* Rust `tokenizers` engine the Python server uses, so it loads
`tokenizer.json` directly and yields **identical IDs**. The checkpoint pipeline (what the Rust
lib runs for `C:\qwen\tokenizer.json`) is:
- **normalizer** NFC,
- **pre-tokenizer** Sequence: `Split` with the GPT-4 regex (`\p{L}\p{M}\p{N}`, Isolated) then
  `ByteLevel` (`add_prefix_space=false`, `trim_offsets=false`, `use_regex=false`),
- **BPE** (vocab 248044, 247587 merges; no dropout/unk/prefix/suffix, `byte_fallback=false`),
- **added / special tokens** (33; `endoftext`=248044, `im_start`=248045, `im_end`=248046,
  `tool_call`=248058, `/tool_call`=248059, `</think>`=248069, vision pads) matched whole
  (`normalized=false`),
- **decoder** ByteLevel (`errors=replace`).

We still own, on top of the backend:
- an **incremental** decoder that buffers partial UTF-8 across tokens (replaces
  `tokenizers.decoders.DecodeStream`),
- **content special-token handling** (`content_tokens.py`): special-token strings in client
  content encoded as text, with per-turn "remember" of which were model-written.

Assert the Qwen special-ID table on load (fail fast on a mismatched checkpoint).
**Fallback:** if the binding ever blocks a needed call, hand-roll the pipeline in C# (~600
LOC); parity is guaranteed by the oracle diff either way.

### 6.2 Jinja engine (`Server.Templates.Jinja`)
Implement the Jinja2 subset the Qwen `chat_template.jinja` uses:
- statements `if/elif/else`, `for`, `set`, `macro`/`call`, `filter`, `raw`; whitespace
  control with `trim_blocks` + `lstrip_blocks`.
- expressions: `and/or/not`, comparisons, slicing, `~` concat, `|` filters,
  `is defined`; `.items()`, `namespace()`.
- custom `tojson` filter (Unicode-preserving, no HTML-escape, `ensure_ascii=False`) and
  a `raise_exception` global.
- render context: `messages`, `tools`, `add_generation_prompt`, `enable_thinking`,
  `reasoning_effort`, plus `*_token` special tokens from `tokenizer_config.json`.

---

## 7. Phasing and milestones

> **Current state (working tree, uncommitted):** solution builds clean (0 warnings) and the
> suite is **290/290**. Landed since M4.2: the thinking split and think-cap continuation
> (M4.4), the whole tool stack - schema/work budget, request validation, call frame and
> invoke scanners, call parse/stream/output, tool rendering into the chat template, tool-history
> normalization, and the HTTP/SSE wiring (M4.3 partial), and the end-of-turn guard plus the
> first server-log metric lines (M4.4 complete). Structured output, logprobs, vision,
> RA-8 content tokens, and cache/shared-prefix token math are not started.

### Phase 1 - usable Qwen OpenAI server (chat + stream + tools + structured)
- **M4.0** Tokenizer (`Microsoft.ML.Tokenizers` <-> `tokenizer.json`) + Jinja engine.
  Build first; everything depends on them. (Manual spot-check of IDs/renders advised.)
  - *Status:* tokenizer done (`Server.Tokens`: exact Rust ID parity + custom ByteLevel/incremental
    decode, oracle-diffed). Jinja engine done (`Server.Templates.Jinja`: hand-rolled subset -
    `if/elif/else`, `for`(+`loop`/tuple targets/`else`), `set`(name + `namespace` attrs), `macro`
    (defaults, defining-scope closure), `filter`, `raw`, inline-if, `~`, `in`/`not in`, `is` tests,
    slicing, method calls, `trim_blocks`/`lstrip_blocks`, and the `tojson`/`raise_exception`
    environment). Byte-for-byte parity vs the jinja2 oracle on the real `chat_template.jinja`
    across 21 scenarios (`JinjaParityTests` + golden `py_jinja.json`, regenerated by
    `dotnet/tools/parity/jinja_oracle.py`).
- **M4.1** `Server.Engine` serial + batch `op` dialects, tested against **ported fake
  engines** (`server/tests/fake_engine.py`, `fake_batch_engine.py`,
  `fake_replay_engine.py`) - no GPU needed.
  - *Status:* serial dialect done (`SerialEngineBackend`, 8 tests) and the **core** batch
    dialect done (`BatchedEngineBackend`: `open`/`prefill`/`step`/`verify_step`/`spec_step`/
    `close`/`ping`, `batch_end` framing, `request_id`+`slot_generation` correlation, open
    rejection, admission refusal - 9 tests vs `fake_batch_engine.py`). Deferred batch modes:
    state-disk/`stage`, tiers, slot checkpoints, image slices, dead ends, interleaved prefill,
    draft stats, and the optimal scheduler (the C# driver is correct-but-simple).
- **M4.2** HTTP/SSE + OpenAI `/v1/chat/completions` + `/v1/completions`
  (non-stream -> stream) end-to-end vs `crucible.exe`.
  - *Status:* **core happy-path** done (`Server.Http`: `ChatService` validate->encode->drive->respond,
    `ResponseBuilder` OpenAI bodies + SSE chunks, `Program` endpoints + error mapping). Covers model
    check, messages/prompt, `max_tokens`, sampling, `stream` + `stream_options.include_usage`, `stop`,
    `return_token_ids`, unknown-field/range rejection. 5 `ChatServiceTests` (non-stream body, stream
    frame sequence, `include_usage`, text-completion, mid-stream engine-error) run against
    `fake_engine.py` + the real `C:\qwen` tokenizer/template; 8 `HttpHostTests` (`WebApplicationFactory`)
    cover the ASP.NET pipeline itself - routing, JSON parsing, SSE content-type, 400/404 error mapping,
    and the no-engine 503 (`ChatService` is registered in DI and resolved via `GetService`). Full suite
    79/79 at that point. Deferred to later
    milestones: tools, thinking split, structured output, logprobs, vision, RA-8 injection hardening.
    Real `crucible.exe` end-to-end still pending the gfx1151 target.
- **M4.3** Tokenizer + template integration (real prompts, cache/shared-prefix token math).
  - *Status:* **partial.** The real `C:\qwen` tokenizer and `chat_template.jinja` drive every prompt:
    `ModelTokenizer.RenderChat` renders messages, tools, `tool_choice`, `enable_thinking` and
    `reasoning_effort`, and the rendered prompt round-trips through encode/decode. Tool rendering is
    verified byte-for-byte against the *real* Python `server.template.ChatTemplate` (not just the Jinja
    context) by a second oracle, `dotnet/tools/parity/template_oracle.py` -> `py_template.json`, over 14
    scenarios in `template_scenarios.json` (`ModelTokenizerTests.Rendered_Chat_Prompt_Matches_Oracle`):
    tool blocks, `tool_choice` none/required/named (including the system instruction it injects), a
    function's `strict` flag, non-ASCII descriptions, schema value kinds, and four tool-history shapes.
    Not ported: cache/shared-prefix token math (`prefix_marks.py`) and RA-8 content-token injection.
- **M4.4** Tools + thinking split + stop sequences.
  - *Status:* **complete.**
    - *Thinking split* (`Server.Thinking`): `ThinkSplitter` separates reasoning from answer with the
      end-tag token charged to reasoning; `CompletionAccumulator` runs decode -> split -> client stop
      filter in that fixed order, and `ResponseBuilder` emits `reasoning_content` plus
      `usage.completion_tokens_details.reasoning_tokens`.
    - *Think cap*: `ThinkBudget.Cap` bounds a thinking reply, `MarkClosed` force-closes the block at the
      cap, and `GenerationDriver` submits a continuation job (or `ResumeBounded` picks the answer up when
      the model closed its own block first). `fake_engine.py` gained `;`-separated per-request
      `FAKE_TOKENS`/`FAKE_FINISH` so one script can drive both jobs.
    - *Stop sequences*: `StopFilter` holds back a partial match and reports `stop_reason`; an end-of-turn
      token ends the reply without a second token ID.
    - *Tools* (all in `Server.Model`, not a separate `Server.Tools` project): `JsonValue` (the `object?`
      convention, `json_value`, `history_arguments`), `WorkBudget`, `ToolSchema`, `ToolRequests`
      (definitions, choices, and history normalization), `ToolFrame`/`ToolInvoke` (the two call grammars),
      `ToolCalls`/`ToolCallStream`/`ToolOutput` (parse, stream deltas, fallback and unchecked codes), and
      the HTTP wiring in `CompletionAccumulator`/`GenerationDriver`/`ResponseBuilder`/`ChatService`
      (`message.tool_calls`, `finish_reason: "tool_calls"`, streaming tool deltas,
      `usage.tool_call_fallback`/`tool_call_invalid`). Tests: `JsonValueTests`, `WorkBudgetTests`,
      `ToolSchemaTests`, `ToolRequestTests`, `ToolFrameTests`, `ToolInvokeTests`, `ToolCallsTests`,
      `ToolCallStreamTests`, `ToolOutputTests`, `ToolHistoryTests` (35) and `ToolHttpTests` (5).
    - *End-of-turn guard* (`GenerationDriver.KeepEndOfTurnAsync`, http.py `keep_end_of_turn`): an
      end-of-turn token inside the reasoning or an open tool call is written as its plain text
      (`QwenTokenizer.EndOfTurnTextIds`) and the reply goes on in a continuation job, bounded by the
      think cap while the block is still open; the limits (16 reasoning / 4 tool call) mirror
      `END_OF_TURN_KEPT`, a kept text matching a client stop string ends the reply, and
      `calls_from_reasoning` makes the calls of a reasoning that parses as complete calls at finish
      (`usage.completion_tokens_details.tool_call_from_reasoning`). Toggle: env
      `CRUCIBLE_END_OF_TURN_GUARD=on|off` (default on). Tests: `EndOfTurnGuardTests` (12).
    - *Server-log lines* (`ServerLog`, metrics.py): `crucible_error` (tool fallback),
      `crucible_tool_pass` (schema-only failures) and `crucible_end_of_turn_kept` - one JSON object
      per line through a swappable sink; moves to `Server.Observability` in M4.11. Tests:
      `MetricsLineTests` (3). Suite 290/290.
- **M4.5** Structured output (`response_format`/`json_schema`/`structural_tag`) vs the
  already-ported xgrammar helper.
- **M4.6** Hosting: CLI/config, API keys, host allow-list, watchdog, framework-dependent
  publish + Windows service.

### Phase 2 - parity completion
- **M4.7** Anthropic `/v1/messages` adapter.
- **M4.8** OpenAI Responses API (+ strict).
- **M4.9** Vision (Magick.NET; Qwen vision placeholders + pixel temp files).
- **M4.10** Session replay / state-disk flags + conversation cache.
- **M4.11** Metrics / log-line parity (`crucible_turn`/`decode`/`error`), draft stats,
  timings.
- **M4.12** Load / performance pass.

---

## 8. Vision (Phase 2) - Magick.NET specifics
- Package `Magick.NET-Q16-x64` (win-x64 native only).
- Format allow-list PNG/JPEG/WEBP/GIF/BMP; read dimensions via `MagickImageInfo`
  **before** full decode; set ImageMagick pixel/width/height resource limits to mirror
  the decompression-bomb guard (`max_pixels * DECODE_FACTOR`).
- `smart_resize` is pure math (unchanged): multiples of `UNIT=32` within
  `min_pixels`/`max_pixels`.
- Alpha -> **opaque white** composite (RGBA/LA/PA and indexed `tRNS`).
- Resize with `FilterType.Catrom` (Catmull-Rom, close to PIL `BICUBIC`); sRGB, no profile
  surprises. Not bit-exact; the engine normalizes, so it affects quality only.
- Output tight **row-major 8-bit RGB** (`H*W*3`) to the private pixel file;
  `sha256(pack("<II",h,w)+rgb)` digest.

---

## 9. Risks

1. **Tokenizer ID parity** - largely retired: `Tokenizers.DotNet` runs the same Rust engine as
   the Python server. Residual risk is the binding's API surface, not the IDs.
2. **Jinja template fidelity** - building a correct subset; risk on template features.
3. **Structured-grammar byte-parity** - must match what the engine's xgrammar accepts.
4. **Vision pixel parity** (PIL vs Magick) - quality only, not correctness.
5. **Performance expectation** - gains are in concurrency/JSON/scheduler, not decode.
6. **No validation** - divergence surfaces in production.

---

## 10. Kickoff inputs (locked)
- **Checkpoint/tokenizer:** `C:\qwen` (`tokenizer.json`, `tokenizer_config.json`,
  `chat_template.jinja`); `Qwen2Tokenizer`, `model_max_length` 262144.
- **Engine exe:** `build\crucible.exe` (on the target, next to the server).
- **Surface:** host `0.0.0.0`, port `8790`, no API key, allow-all hosts, ctx `262144`,
  4 streams. (Open to the network - trusted LAN only.)
- **Topology:** server runs on the gfx1151 target next to `crucible.exe`; develop/test on the
  gfx1103 build box with fake engines, real e2e on the target.

## 11. Effort
Full scope, one engineer: roughly **several weeks to a couple of months**, dominated by
M4.0 (tokenizer + Jinja), M4.5 (structured), and M4.7-M4.8 (two extra API dialects).
Phasing (Phase 1 first) delivers a usable server well before full parity.
