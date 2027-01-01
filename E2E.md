# Automatic web routing for sing-box

This fork targets v2rayN 7.25.6 **Avalonia Desktop**. Configure the outer group once. The automatic policy runs while that group is active.

1. Set the subscription’s **Next proxy** to the unique remarks of one exit. Leave **Previous proxy** empty and full configuration templates off.
2. Edit the top-level **Policy group**. Keep the child groups and their subscription filters. Choose **sing_box** as the core.
3. Set **Policy group type** to **E2E auto test and select** and activate the group. The setting persists across restarts.
4. Watch **Messages** for decisions. Choose **E2E pools** in its toolbar to inspect all fronts, filter by name or pool and see the last probe and cooldown expiry. Select **Least ping** to disable this policy before returning to an unmodified client.

在最外层策略组中保留原有子组，使用 **sing_box**，把 **策略组类型** 改为 **E2E 自动测速与选路**，保存并启用该组。程序沿用所在订阅的唯一固定落地，启动后自动测、自动切换。可在“信息”中查看首请求、后续请求、抽测数量和冷却数量。两条链路表现接近时，会通过同一落地访问 Cloudflare 的小资源，比较加载时间。在“信息”工具栏点击 **E2E 节点池**，可查看全组、搜索节点名称或筛选所属池。切回“最低延迟”即可关闭。

## Clash subscriptions

In the subscription editor, enter one original Clash YAML URL, leave conversion, additional URLs and custom core type empty, then enable **Split Clash nodes locally** and update the subscription. Choose this subscription in the child policy group that supplies fronts. Keep the fixed exit on the outer group. Reload the core if the running pool still shows the old list.

Splitting reads inline `proxies` only. It supports basic VMess, VLESS and Trojan over TCP, WebSocket or gRPC, and plain Shadowsocks. Unsupported entries such as plugins, Reality options and chained proxies are skipped. The status shows the imported and total counts. It ignores provider rules, groups, DNS and controller settings. Leave splitting off for whole-file Mihomo import. This option is off for existing subscriptions.

A refresh with no usable matches keeps the previous nodes. A successful refresh replaces only subscription-managed nodes with the accepted subset. A unique name within the subscription and protocol keeps its profile ID when the endpoint changes. Use a separate subscription if you want to keep a whole-file profile too.

订阅分组中填入原始 Clash YAML 地址，清空转换目标、更多地址和自定义 Core 类型，勾选 **本地拆分 Clash 节点**，保存后更新该订阅。把它选入现有前置策略组，外层固定落地保持不变。只读取内联节点，不导入订阅方的规则和策略组。更新时会跳过不支持或不符合筛选条件的条目。若没有可用条目，保留上次配置。

## Subscription and monthly preference

**E2E pools** shows the front’s subscription and the policy group(s) that directly include it. Filter by either name, node or pool. Shared fronts appear once. The plan reads names when the core starts. Renaming a group does not change route history.

The subscription or direct group name must begin with a separate **月付** or **Monthly** label, such as `月付 - East`. Brackets are supported. A conflicting **不限时**, **不限期** or **PAYG** prefix disables the bonus. Node names and provider URLs are never used to infer payment type.

Monthly routes receive a 5 ms historical score reduction by default. Among successful live probes, a monthly route with no strikes or cooldown and within the jitter cap can lead if its adjusted and instantaneous costs are each at most 5 ms slower than the raw winner. The measurements stay unchanged. A switch relying on this preference also needs both comparisons against the current route, an expired hold and at least three consecutive wins by the same candidate. Normal clear wins and failure recovery keep their own rules. Set `MonthlyBonusMs` to 0 to disable this preference.

在 **E2E 节点池** 可按订阅、直接所属策略组、节点或池名筛选。订阅或直接策略组以“月付 - ”或“Monthly - ”开头时自动识别，遇到“不限时”等冲突标记则不加分。默认月付历史分减 5 ms，原始测速不变。仅凭月付优先切换时，综合与即时耗时都不能慢超过 5 ms，必须已过保持期，且同一候选至少连续三次达标。将 `MonthlyBonusMs` 设为 0 可关闭。

## Live settings

Expand **Live settings** in **E2E pools**. Edit the values and review the previous pair against the ordinary margin. This preview holds the pair fixed and excludes the hold and confirmation rules. **Set margin to 40 ms** changes just the minimum, maximum and percentage. **Save and apply** persists global automatic settings and wakes the worker for a new round without restarting the core. A changed policy resets pending wins and page samples but retains the hold and rate limit.

在 **信息 → E2E 节点池 → 自动选路参数** 调整。预览沿用上一轮的一对线路，显示常规门槛和月付优先判断。**填入固定 40 ms** 只改上下限和领先比例。点击 **保存并应用** 后，下一轮使用新参数，保留冷却和切换保持期。默认要求综合与即时优势都达到当前基础分的 15%，最低 15 ms，最高 80 ms。抖动只计入评分。

### File editing

Automatic mode creates `guiConfigs/e2e-routing.json` alongside the active `guiNConfig.json` on first use. The panel writes the same file using a temporary file and rename. While this policy is active, the client checks file metadata once per second, loads changed settings and wakes the worker. A running probe may finish before new settings take effect. An invalid edit keeps the last good in-memory settings and emits a message. At a fresh startup an invalid file leaves defaults in effect. Missing properties use their defaults, including when a previously customized property is omitted. Keys are case sensitive. Use UTF-8. Comments and trailing commas are accepted. Saving reformats the document and removes comments.

This version accepts additive settings from future versions. It applies known fields and reports a count of unrecognized fields. The panel rereads the file before saving and retains unknown values, including nested objects and arrays. They stay out of the worker settings and round logs. A nonempty file consisting solely of unknown top-level fields leaves the current runtime settings in place. An empty object restores defaults. Duplicate keys, invalid known values and malformed JSON still fail validation. Files must fit within 64 KiB, including after a panel save. Earlier builds that enforce strict field names need a one-time upgrade. Keep a copy of the old JSON when rolling back to those builds.

首次启用会自动生成 **guiConfigs/e2e-routing.json**，与实际使用的 guiNConfig.json 在同一目录。保存后约一秒检查变更，下一轮生效。文件有错会提示并保留内存中的有效参数。面板保存会重新排版并移除注释。字段区分大小写，缺失项取默认值。

从本版开始，新版本增加字段时，旧版会应用认识的配置，提示未识别字段的数量，并在面板保存时保留这些字段及其嵌套值。如果顶层只有未知字段，保持当前运行参数。写入空对象 `{}` 可恢复默认值。重复键、已知参数类型错误或越界仍会被拒绝。文件读写上限均为 64 KiB。更早的严格校验版本需要先升级一次。

| Key | Default | Range | Meaning |
| --- | ---: | ---: | --- |
| MonthlyBonusMs | 5 | 0–15 | 月付优先 / monthly tolerance |
| MinimumMs | 15 | 1–1000 | 最小优势 / minimum advantage |
| MaximumMs | 80 | MinimumMs–1000 | 最大门槛 / cap |
| GainPercent | 15 | 0–50 | 领先比例 / relative margin |
| JitterFactor | 1 | 0–5 | 抖动权重 / deviation multiplier |
| StaleMinutes | 30 | 5–180 | 过期分钟 / freshness |
| ReserveJitterMs | 100 | 10–500 | 入池抖动上限 / pool deviation cap |
| SamplePenaltyMs | 50 | 0–200 | 小样本惩罚系数 / sample penalty scale |
| TimeoutSeconds | 5 | 2–10 | 客户端探测秒数 / client deadline |
| DegradedPercent | 50 | 20–200 | 劣化比例 / slowdown trigger |
| HoldMinutes | 15 | 0–120 | 保持分钟 / minimum hold |
| RequiredWins | 2 | 2–5 | 常规确认次数 / normal wins |
| ConfirmSeconds | 10 | 3–120 | 复测间隔 / confirmation delay |
| IntervalMinutes | 5 | 1–60 | 常规巡检最大间隔 / maximum regular interval |

To try a fixed 40 ms margin, set `MinimumMs` and `MaximumMs` to 40 and `GainPercent` to 0. Leave other keys unchanged.

## Business failures and selection history

The optional `CircuitBreaker` object inside `guiConfigs/e2e-routing.json` uses these defaults. Existing files work without edits. Save from the pools panel once to emit these keys. Edit them in JSON while automatic routing is running.

```json
{
  "CircuitBreaker": {
    "Enabled": true,
    "BurstSeconds": 15,
    "BurstErrors": 3,
    "RecheckSeconds": 60,
    "WindowSeconds": 60,
    "Errors": 5,
    "DistinctTargets": 3,
    "SharedGuardSeconds": 120,
    "CooldownMinutes": 15,
    "MaxCooldownMinutes": 2880
  }
}
```

| Field | Range | Effect |
| --- | --- | --- |
| Enabled | boolean | Enable forced switching from business errors. Early checks still run when disabled. |
| BurstSeconds / BurstErrors | 1–300 / 2–100 | Early check trigger. |
| RecheckSeconds | 5–600 | Rate limit for each trigger. The circuit may wake a second check during burst throttling. |
| WindowSeconds / Errors | 5–600 / 2–500 | Rolling interval and minimum connection error count. |
| DistinctTargets | 2–Errors | Minimum distinct hostnames or IPs, ignoring ports and case. |
| SharedGuardSeconds | 10–3600 | Suppress another forced switch after a trip. Confirmed primary failure can still fail over. |
| CooldownMinutes / MaxCooldownMinutes | 1–2880 / CooldownMinutes–2880 | Per-route exponential backoff, doubled on repeat trips within 48 hours. Changes apply to future trips. |

Only matching core output for the active E2E tag contributes. This includes Shadowsocks, VLESS and Trojan outbounds. The desktop process must capture the core errors. The rule recognizes outbound setup 429/503 and explicit TCP dial timeouts or refusals. A packet error without a destination can prompt a check but cannot trip the circuit. Primary, Cloudflare 204 and small-resource probe hosts are excluded. Destination hashes stay in a bounded in-memory window of up to 4096 failures. The core error line does not identify the inbound. This is a proxy for business connection failures and cannot count application HTTP errors or distinguish all retries.

A trip can override a healthy primary score and the minimum hold. The best successful primary alternative must also return 204 from the separate Cloudflare check. A shared failure guard prevents repeated forced switches. The regular confirmed primary failover still works independently. The old route enters persistent cooldown only after selector confirmation. A restart resets the short error window and guard.

自动策略运行时，在已有 JSON 顶层增加 `CircuitBreaker`。未填写时沿用默认值。先复测，跨目标错误达标后验证备用，成功切换才冷却旧线路。检查公共故障时暂缓连续熔断。保留原有主探测故障转移。旧版不识别新字段，回滚时恢复原 JSON。

### Silent traffic stalls / 流量停滞

Merge this section into the top level of `guiConfigs/e2e-routing.json`. Changes take effect on the next sampler cycle and reset the observation window without clearing pending latency wins. Older files use these defaults.

```json
{
  "TrafficStall": {
    "Enabled": true,
    "WindowSeconds": 30,
    "MinConnections": 15,
    "MinDomains": 5,
    "RecheckSeconds": 60
  }
}
```

- While an automatic E2E group runs, observe the active selector's connection deltas from the local controller. A full window with zero received bytes, enough new connections and enough distinct hostnames on those connections wakes the probe worker. Direct traffic, old routes and pinned probes are excluded. IP literals do not count as domains. Any active download resets the window, including bytes on an existing connection.
- The sampler polls every `Journal.SampleSeconds` seconds, capped at one third of the window (rounded down) when enabled. The initial snapshot, controller loss, a route change or a gap exceeding three intervals requires a fresh baseline. Short connections between snapshots may be invisible. A single busy download can mask a partial outage.
- Recheck at most once per `RecheckSeconds` on the same route. A stall alone never trips the business breaker. With a healthy primary, the stall check cannot award a latency win or initiate a page comparison. Existing failure rules still apply. Two hard failures on the active route plus a successful alternative permit failover. When appropriate an independent Cloudflare 204 check requires two connection failures with a working alternative. A simultaneous business breaker retains its own verification rules.
- With `Journal.Domains` off, the sampler still works in memory. Round records include only aggregate stall evidence and the route tag. The matrix marks affected rounds with `TrafficStall`. Disable both domain logging and stall detection to stop connection polling.

自动 E2E 策略组运行时，默认在当前链路连续 30 秒下行 0 B、新增至少 15 条连接且覆盖至少 5 个域名时唤醒复测。直连、旧链路和测速请求不计入。停滞信号只触发复测，故障确认且有可用备用线路才执行故障切换。同一路线持续停滞时默认每 60 秒最多复测一次。单节点模式不启用此机制。采样可能漏掉短连接，其他连接持续下载也可能掩盖局部故障。

`WindowSeconds` 范围 10–300 秒，`MinConnections` 范围 2–10000，`MinDomains` 范围 2–100，`RecheckSeconds` 范围 10–3600 秒。修改后热加载并重新积累窗口。关闭域名记录仍可检测，轮次记录只保存停滞统计和线路标识。

### Local usage journal

`guiConfigs/e2e-usage.jsonl` appends one JSON event per line. Start opens a segment. Switch closes From and opens To, Stop closes From. At and Since include the local offset. DurationMs measures elapsed selector time for From, including idle time. It cannot measure transferred bytes or existing connections on the previous route. Reason distinguishes confirmed latency, degraded performance, monthly preference, page comparison, primary failure, cross-check, business failure and observed external changes. The worker samples the selector about every five seconds while waiting. Changes between observations can be missed. Checkpoint records cumulative elapsed time every minute when observed. Group by Session and Since, prefer the closing Switch or Stop, and use only the last checkpoint if a crash leaves a segment open. Never add checkpoints together. Node, subscription, group and exit labels are local private data. The usage file omits access destinations, raw errors and credentials. Archive or remove older logs when the client is closed.

## Round history and connection matrix

Merge the following top-level object into the existing `guiConfigs/e2e-routing.json`. These are the defaults. Domain collection is opt-in. Set `Domains` to true only if you want to keep local plaintext browsing metadata, including background applications and direct connections.

```json
{
  "Journal": {
    "Rounds": true,
    "Domains": false,
    "SampleSeconds": 3,
    "RetentionDays": 14
  }
}
```

- The worker writes `guiConfigs/e2e-history/rounds-YYYY-MM-DD.jsonl` once per measured batch. Session joins with the usage journal. The first round of each worker/day includes the plan catalog. Every sample includes its actual tag and source labels. Attempts retain request status and elapsed milliseconds, including failures and retries. A zero status means no HTTP response. Timing is the final attempt used by the policy. Rank and switch details, cross-checks and optional page results are separate.
- For replay, order complete rounds by session and At. Use the settings snapshot, per-route frozen Reference, provider fingerprint and post-probe jitter. Exclude soft failures and samples without a reference. Evidence stores ratios, threshold signals, provider trip count, votes, last evidence time, refresh and state. Keep insufficient rounds for vote expiry. Interrupted or superseded rounds can contain partial results. Exclude them from decision analysis. Replaying different thresholds cannot reconstruct unobserved alternatives or the traffic after a hypothetical switch.
- With Domains enabled, the worker samples the local controller every SampleSeconds (1–60). `traffic-YYYY-MM-DD.jsonl` groups observed connection counts and byte deltas by host and actual route. The selector chain identifies user traffic. Pinned probes skip the selector. Direct connections are separate. Missing names and IPs use an empty host. No paths, queries, raw connection IDs or process details are persisted. An observed domain may be a background request. Short connections and final bytes between polls may be missed. First observations include existing counters, so restarts may count them again.
- RetentionDays (1–90) applies only to the two new daily file series. Cleanup runs on the first journal write of a day or after a retention change. Disabling logging does not erase previous data. Protect the folder and exported reports. Delete unwanted files while the client is closed. Usage history and exports have separate lifetimes.
- Generate an offline HTML matrix and CSV tables with Python 3.11+ from the repository root. Use a private output directory. Run again to refresh. History is read locally. A fixed 18:00–24:00 cohort allows comparison across settings changes. Evidence shows the actual dynamic mode. The selector-time estimate excludes gaps over 130 seconds. The HTML view shows the first 500 matches after sorting and filtering. CSV includes all rows.

```sh
uv run --offline --no-project python tools/e2e_matrix.py /path/to/guiConfigs ~/share/e2e-report
```

默认开启逐轮记录。要保留域名和流量，请将 Journal.Domains 设为 true。数据只写入本机，包含直连及后台连接。域名记录和导出的报告均为明文，请勿公开。修改参数后热加载。重新运行上面的命令更新矩阵。

## What gets measured

- Automatic shortlisting sends three sequential requests through one HTTP client per route by default. The first includes connection setup. Later requests can reuse the connection if the server keeps it open. All share one five-second deadline by default and stop on failure. Manual checks and the legacy schedule use two requests. A retry has its own deadline. Core log durations may exceed this deadline. Use an HTTPS latency URL ending in 204 that returns HTTP 204. Other paths use HEAD and require a successful response. Redirects are disabled. The timing requests read only response headers.
- For a short series of page requests, the estimate weights the first response 20% and the follow-up 80%. The follow-up estimate uses one response, the average of two or the median of three, depending on the configured request count. Response time alone cannot measure bandwidth.
- Automatic mode can compare two close finalists at most once every 15 minutes per running worker. Each uses the same exit to request one warm-up byte and then 16 KiB from https://speed.cloudflare.com/__down with the bytes query parameter. The test measures time through completion of the second request. It skips a failed or unexpected response. A comparison costs 32 KiB plus two bytes of response bodies, at most about 3 MiB in 24 hours of uninterrupted operation. HTTP, TLS, proxy and other transport overhead are additional. Restarting the core resets the timer.
- The resource comparison measures one small object at one service. It does not reproduce browser rendering, parallel requests, site-specific routing or sustained bulk throughput. Neither mode uses the configured bulk download file.

### Optional scoring comparison / 可选评分对照

Set the top-level `Scoring.Enabled` to true and keep `Journal.Rounds` enabled to compare the same successful samples without making extra requests. Missing fields use these defaults.

```json
{
  "Scoring": {
    "Enabled": false,
    "FirstWeightPercent": 10,
    "ColdCapFloorMs": 1200,
    "ColdCapMultiplier": 4.5,
    "RobustWarm": false,
    "ColdSpikeMs": 1500
  }
}
```

The journal records the comparison in `Samples[].Scoring`. It caps the first response at the larger of the floor and the warm estimate times the multiplier, then weights it by FirstWeightPercent. ColdSpike flags an uncapped first response above ColdSpikeMs. With exactly two warm responses, RobustWarm optionally uses the faster one if the slower one exceeds 1.8 times the faster and the gap is at least 100 ms. This can hide real stalls, so it defaults to off. The matrix appends the fourth timing and comparison fields. Older logs leave these columns empty.

在原 JSON 顶层加入 `Scoring`，设 `Enabled` 为 true 即可在逐轮记录和矩阵中对照。对照只使用已有成功样本，首次尖峰按原始耗时判断。对照参数支持热加载，不影响线上选路、历史分数、EMA 和请求次数。开启 `RobustWarm` 可能低估长尾延迟，默认关闭。独立设置 `Shortlist.RequestsPerProbe` 为 4 才会增加一次请求并在实际选路中使用后续三次的中位数。

## How the automatic policy works

- At core startup the client expands nested groups, interleaves eligible fronts from different groups, removes duplicates and creates a route per front through the same exit. A missing or ambiguous exit prevents activation. Reload the core to pick up membership changes.
- On first use, automatic mode prioritizes all missing routes. It keeps probing the active front and covers up to eight unseen fronts per batch at concurrency two. Batches wait two seconds between runs. With 108 completely new fronts this takes 14 batches. Results are provisional during discovery. A healthy selection is kept until a regular comparison can verify the leading alternatives. Active failure can trigger immediate failover even during discovery. Existing probe timestamps survive restarts and time-slot changes. Subscription additions receive the same priority. Manual checks retain their nine-route limit.
- After discovery, the default shortlist schedule below adapts to pool size. Turning it off restores the previous leader, reserve and exploration schedule. The current route, two-route confirmation, failover and cooldown checks take precedence over ordinary rotation.
- One opportunistic probe within the shortlist can favor uncertainty using a [discounted UCB heuristic](https://arxiv.org/abs/0805.3415). The sample count is capped at five and discounted with a 30-minute half-life. This bonus does not affect live switch decisions.
- Each local three-hour window has its own history across days. An unseen window uses overall history to prioritize probes. Each entry stores the last five successful costs, their median and median absolute deviation, plus a success rate updated with 25% weight on the latest result. The live base is the average of the current cost and the median divided by the success rate (floor 0.2). Add the deviation times the jitter weight (default 1) to get the live score. Historical ranking uses the reliability-adjusted median plus weighted deviation and a small-sample penalty of 50 ms divided by the square root of the observation count. Routes older than 30 minutes or above 100 ms deviation are excluded from the leaders and reserve until refreshed and eligible. Only routes that succeed now can win.
- A strike means failure or a live cost exceeding both 1.65 times the second fastest successful cost and that cost plus 60 ms. Two consecutive strikes trigger 15 minutes of cooldown. An isolated client timeout starts cooldown immediately when another route succeeds. An HTTP 429 or 503 from the probe target leaves scores unchanged. A sing-box 429 or 503 while opening a tagged E2E outbound indicates a connection failure. An in-flight probe that fails with a matching host and tag reports the proxy status when available. Late or differently formatted errors may appear as generic failures. Three matching connection errors on the active tag within 15 seconds wake the worker for a check, limited to once per minute for that selection. Only probe results can trigger failover. Further strikes double the wait through 30 minutes, 1, 2, 4, 8, 16 and 32 hours, capped at 48 hours. Expiry makes a route eligible for a recovery slot. A good probe clears strikes. Failure backoff spans time windows. Slow responses are penalized within their window. The active route is always checked.
- A normal switch requires the same candidate to win twice. Its advantage in both live and adjusted costs must reach 15% of the active base, clamped to 15–80 ms. Jitter never raises this threshold. After at least three observations, two consecutive live costs more than 50% above the median of up to five prior observations waive the hold and halve the percentage, keeping a two-win requirement. After five elevated samples the reference starts learning again. A quick confirmation checks just the pair after ten seconds. Healthy switches have a 15-minute minimum hold.
- For a close pair with history, three small resource comparisons within an hour must all favor the same candidate. Jitter-adjusted median savings must cover the bounded margin plus any disadvantage in the adjusted response score. Separate pair histories survive interleaved tests within one hour and the same time slot. An unfinished pair gets a follow-up slot when possible, subject to the existing probe budget and eligibility checks.
- When a burst wakes the worker, the active probe recovers on retry or the primary target returns 429/503, a retained selection can be checked against https://cp.cloudflare.com/generate_204. This uses the same authenticated two-hop probe path. It sends one GET per check, reads only headers, and requires 204. If the active transport fails, check the best primary-success alternative, then retry the active route on a fresh connection only if the alternative passed. Two connection failures with that verified backup allow failover. Shared failures and unexpected HTTP responses are inconclusive. Cross-checks never contribute to the latency score, delay an already decided failover or run when Cloudflare is already the primary host.
- If the active check fails, it gets one fresh retry. A second failure allows immediate failover to a verified alternative. All-failed rounds leave the selector and reliability scores unchanged. The worker can retry after 30 seconds and try one cooling route. Only one quick follow-up runs per regular round.
- Probes use a separate authenticated loopback port on the running core and the same two-hop outbounds as normal proxy traffic. New proxied connections use the chosen route. Existing connections may stay on their previous route. Direct routing rules stay intact. Reloading cancels the old worker and resets confirmation and hold timers. A manual selector change during measurement takes precedence.

## Automatic shortlists / 自动精选

保留原有的地区或协议过滤即可，不需要填写优选节点名称。硬过滤掉的节点不会出现在内核中，也无法参加轮测。在“信息 → E2E 节点池”中搜索“精选”查看当前名单。精选标记说明探测优先级，可与当前、备用、过期等状态同时出现。名单改变不会强制切换，更不会定时重启内核。

The optional top-level object in `guiConfigs/e2e-routing.json` defaults to the following. Use **Save and apply** once to write it to an older file. Settings are reloaded along with the other policy options.

```json
{
  "Shortlist": {
    "Enabled": true,
    "NormalSize": 11,
    "PeakSize": 8,
    "PeakStartHour": 18,
    "PeakEndHour": 24,
    "RotationSlots": 4,
    "CoverageMinutes": 60,
    "RefreshSeconds": 30,
    "RequestsPerProbe": 3,
    "RotationMinutes": 30,
    "MinSuccesses": 3,
    "ReliabilityPercent": 80
  }
}
```

- Normal and peak sizes are caps (2–100). Local peak hours are start-inclusive and end-exclusive and must align with the existing three-hour history boundaries. The worker recomputes membership from persisted history on each round, including after restart or changing periods. On a change between normal and peak mode while the worker is running, recheck historical shortlist members first, then the remaining eligible routes in batches of up to eight alongside the active route. Rediscover missing routes first. Keep regular hold, confirmation, cooldown and failure protection. A change between two three-hour slots in the same mode only updates rankings.
- RefreshSeconds (15–300) sets the target start-to-start spacing of those batches. Zero disables the extra pass. Time already spent probing counts toward the interval. The worker leaves at least five seconds between regular batches. A confirmation or recovery may interrupt the pass. The pools summary shows the period progress.
- CoverageMinutes (1–1440) targets rolling coverage of eligible routes. Divide the budget by the rounded-up number of background batches. Clamp the start interval to 60 seconds through IntervalMinutes. Zero restores the fixed wait after a regular batch. Recent coverage counts distinct eligible routes attempted during this window, including failed attempts. Cooldowns, slow rounds, confirmation, priority probes, the minimum rotation interval and the one-minute floor can affect actual coverage. RequestsPerProbe accepts 2, 3 or 4. The fourth request is optional and shares the same deadline. Restore 2 or 3 before downgrading to a client with the older validator. Existing JSON values including RotationSlots take precedence over defaults.

默认每轮给池外保留 4 个位置，按可测节点数调整节奏，目标 60 分钟覆盖一轮。平时与晚高峰切换时每 30 秒启动一批，先复测新时段精选候选，再测其他可用线路。保持当前连接，达到切换条件才换线。每条默认发 3 次请求，按 20%、40%、40% 计算一次样本。可设置 RequestsPerProbe 为 2，恢复 20%、80% 的权重。设为 4 时，后续三次取中位数，占 80%，所有请求共用原超时。降级前请改回 2 或 3，避免旧版校验失败。

- Within the current period, use the matching three-hour window first. Other slots from the same period can seed probes with a 15% cost penalty when evidence is thin. Ignore slots over seven days old. Apply 5% per day of age, monthly preference, the jitter limit and a reliability-adjusted median with a sample penalty based on retained successes. Require 2–5 successful observations and 50–100% smoothed reliability according to settings. Cooldowns, strikes and poor current-slot reliability or jitter override old performance. A business trip also requires new successful observations after cooldown before the old score can earn a shortlist place.
- In regular rounds the active route is checked first. Reserve 1–4 places for the longest-waiting outsiders. RotationMinutes (5–1440) is a minimum interval for this queue, not a deadline. At four per round, 102 waiting routes need 26 ordinary rounds spaced about 138 seconds apart for the default one-hour target. The wait can change with membership, failures, discovery and confirmations. A soft failure yields its place without refreshing its score. Overdue recovery, promising samples and unfinished page comparisons can earn extra probes. If an outsider comes within 15% of the best live incumbent or shortlisted sample, one trial candidate can get up to MinSuccesses minus one follow-ups. Sparse lists can also probe provisional contenders. The overall cap remains nine routes.
- Shortlist members receive more probes. A newly successful outsider can challenge immediately under the normal confirmation rules. Live failover can use a successful backup from either pool. Eligibility in the shortlist alone never forces a switch. The historical rank shown separately still uses the current three-hour slot or overall history.
- Related implementations include [Mihomo latency tolerance](https://github.com/MetaCubeX/mihomo/blob/Meta/adapter/outboundgroup/urltest.go), [Envoy passive and active failure detection](https://www.envoyproxy.io/docs/envoy/latest/intro/arch_overview/upstream/outlier) and [RON route hysteresis](https://web.mit.edu/6.1800/www/readings/papers/ron.pdf). These parameters are local engineering defaults.

## Adaptive peak and catch-up checks

Merge this top-level object into `guiConfigs/e2e-routing.json` alongside `Shortlist`. Omitted fields use the defaults below. Settings reload between batches. Invalid settings keep the last valid values. Both features must be enabled for adaptive behavior.

```json
{
  "AdaptivePeak": {
    "Enabled": true,
    "LatencyIncreasePercent": 30,
    "FailureRatePercent": 25,
    "JitterMultiplier": 1.5,
    "EnterConfirmRounds": 2,
    "ExitConfirmRounds": 3,
    "EvidenceTimeoutMinutes": 10,
    "PeakCoverageMinutes": 30,
    "ResumeRefreshMinutes": 30,
    "StartupRefreshMinutes": 60,
    "RefreshOnNetworkChange": true
  }
}
```

- Local hours seed the mode. Compare each route with its own stable normal slots from the last week, falling back to overall history. Freeze references until the worker, network, or detection settings reset. A batch needs four comparable routes across at least two subscriptions and two successes. Soft errors and confirmation pairs cannot vote.
- A median cost rise of 30%, median jitter ratio of 1.5 (20 ms reference floor), or 25% hard failures must affect multiple subscriptions. Circuit trips on two subscriptions within ten minutes also count. Two bad votes confirm congestion, three healthy votes confirm recovery. After ten minutes without enough evidence, clear pending votes and keep the confirmed mode. Confirmed congestion can continue past midnight. A single subscription relies on the clock.
- Normal and peak rolling coverage targets default to 60 and 30 minutes. The shorter target applies during peak if rolling coverage is enabled. A mode change, clock boundary, missed boundary on startup or stale history starts a batched refresh. With no history, discovery handles startup. A worker heartbeat gap of at least 30 minutes or a stable gateway/interface change also triggers one pass. Network checks compare local data in memory only. Shortlist.RefreshSeconds set to zero suppresses extra passes. Cooldowns and switch confirmation still apply.

在原 JSON 顶层合并 AdaptivePeak，保留其他设置。默认离上次探测满 60 分钟或启动时跨过时段边界就补测。运行中暂停满 30 分钟、网络变化经两次采样确认、拥堵或恢复得到确认时也会分批复测。日志显示可比样本、失败数、延迟与抖动相对基线的比值和补测原因。补测不会强制切换线路。

## Route health and passive comparisons / 线路健康与后台对照

Merge these optional top-level sections into `guiConfigs/e2e-routing.json`. All fields below show defaults. The pool editor preserves both sections. A shadow-only edit takes effect on the next ordinary batch and resets the comparison series without waking the probe worker or clearing live wins.

```json
{
  "Health": {
    "PreserveDegradation": true,
    "ElevatedMs": 400,
    "MinimumSamples": 4,
    "FailurePercent": 50,
    "MinimumProviders": 2,
    "ConfirmRounds": 2,
    "MaxGapSeconds": 120,
    "VerifyOnAlert": true
  },
  "Shadow": {
    "BaselineEnabled": true,
    "TailEnabled": true,
    "EmaEnabled": true,
    "EmaHalfLifeSeconds": 180,
    "HistoryDays": 7,
    "BucketMinutes": 30,
    "MinimumSamples": 8,
    "MinimumBuckets": 3,
    "JitterPercent": 25,
    "ExcessPercent": 35,
    "BlendPercent": 50,
    "TailFloorMs": 400,
    "TailMultiplier": 1.5,
    "TailWindow": 5,
    "TailHits": 2,
    "TailGapSeconds": 600
  }
}
```

- `Health` affects live checks. A measured congestion or recovery refresh keeps the active route's recent reference and degradation count by default. A new challenger must still earn confirmation. Network changes, resume, clock boundaries and route changes discard stale degradation evidence.
- `Health.Global` can be inconclusive even while `Evidence.State` retains the previous mode. `Health.Active` describes the route at the start of the batch. The first health vote uses previously successful fronts without strikes or cooldowns. Target 429/503 is excluded. Timeouts and proxy handshake failures count. Single-subscription batches cannot establish or clear a cross-provider episode.
- A suspect vote schedules another batch at the shorter of `ConfirmSeconds` and `Health.MaxGapSeconds`, subject to completion of the running probes, the five-second minimum pause and pending selector confirmations. The next eligible batch prioritizes the same routes within the nine-probe budget. A newly striking or cooling peer may be checked once for this vote. Business cooldowns are respected. These diagnostic probes appear in `HealthChecks` separately from `Samples` and cannot update scores, cooldowns, shortlist, global votes, EMA or the selector. Both arrays record pre-probe eligibility (`KnownBeforeProbe`) and ballot membership (`CanVote`).
- The configured number of qualifying failure votes opens one episode. Small batches and single-provider evidence cannot rearm the alert. Recovery needs at least `MinimumSamples` non-soft observations, a failure rate strictly below `FailurePercent` and successes from at least `MinimumProviders` distinct subscriptions. A new worker, network change, resume or health setting change resets detection. Other tuning edits leave the episode intact. The alert can prioritize up to two reliable alternatives, preferring fresh ones. Selection still requires a live result. `RawTotal` and `RawFailed` include all non-soft probes, including diagnostics.
- `Shadow` uses only completed measurements. Leave `Journal.Rounds` enabled. The background reader scans prior local dates in the retention window when needed, skipping peak hours and incomplete lines. Matching uses the exit name, provider digest and full front name. Renames may lose history and reused names can inherit it. The live detector keeps its own references. Shadow estimates use medians of bucket medians. Record median absolute deviations, bucket counts, most recent timestamps and separate first/warm ratios. Source windows appear on first use per snapshot. While history loads, the comparison falls back to original references and reports `Loading`.
- The guarded comparison replaces a noisy or high reference only when sufficient history exists. The mixed version interpolates between original and guarded. The tail signal requires the latest active observation to exceed both the floor and a multiple of the guarded baseline, with enough recent hits and a qualified score alternative. The time-weighted EMA decays by elapsed seconds. Score and EMA choices each require both their own advantage and the instantaneous gain to meet the regular margin. These signals omit live hold, confirmation, monthly preference and outage handling. They cannot request probes or change live selection.
- The matrix shows these signals alongside actual selection. Next-batch comparisons require the immediately following complete batch within ten minutes in the same session. Missing probes are left blank. Observed failures are marked explicitly. This is a selected sample, not a counterfactual latency estimate for the entire policy.

在原 JSON 顶层合并以上两段。首次投票只统计此前成功且未处于失败或冷却状态的线路。可疑批次会优先复核同批线路，每轮仍最多 9 条。新进入冷却或累计失败的候选只做诊断，单独写入 HealthChecks，不改变评分、冷却、EMA 或选路。业务熔断仍受保护。跨订阅故障持续期间只告警一次。恢复要求样本量达标、硬失败比例低于门槛且成功订阅数达标。单订阅批次和样本不足的批次不能解除告警。Shadow 只在已有探测上计算历史修正、长尾和 EMA，单改这里的参数不会额外测速。保留 Journal.Rounds 为 true，重跑矩阵脚本后可查看“后台对照”“逐轮测速”和“拥堵证据”。同一轮的真实结果以 After 为准，后台建议不会直接切线。

## Reading a decision

**Tested 9/108** means nine probes out of 108 candidate routes. **Explored** counts distinct routes with a retained probe attempt, including failures. The current-round rank uses only successful live observations. It includes first and repeat times and adjusted cost for the top two. The reason line reports whether the minimum hold, bounded threshold, a confirmation, a failure or a 16 KiB comparison determined the choice. Gains are relative to the route before a switch. Both adjusted and live gains must clear the margin in a normal latency-based switch.

Failed probe details pair the core tag with the configured front and exit. A tag identifies the selected outbound. It cannot establish which hops completed a handshake.

The group ranking uses historical estimates from the current slot or overall history. Lower estimates are better. A dash marks an unranked route. Counts and membership are refreshed after each batch. The active route is counted once, separately. The two best eligible alternatives are leaders, the next twelve form the reserve and other eligible routes rotate. Routes with an initial strike, no usable result or expired cooldown await recheck. Cooling routes wait until their retry time. Unseen routes have no retained attempt. Changing performance can move a route in either direction. The window reads the latest snapshot without issuing additional requests.

## Manual checks and storage

For a one-off check, select individual fronts and right-click **Incremental E2E speed test…** (**E2E 增量测速…**). Choose **Choose fixed exit** (**选择固定落地**), select an individual exit and click **Test routes** (**开始测速**). Up to nine routes are tested serially, using only the latency URL. This leaves the active selector and standard speed columns unchanged. The front determines the core. Both profiles must work with it. Subscription wrappers are ignored in this dialog.

The local SQLite table E2eWebHistory is keyed by a digest of the two profiles, core and latency URL plus an optional time window.

For subscribed profiles, a unique name within the same subscription and protocol survives replacement of internal IDs, credentials and addresses. Matching normalizes Unicode, whitespace and case, preserving numbers and region labels. Duplicate names require matching host and port. Ambiguous or unnamed profiles and manual entries use their full profile. A new or renamed node starts fresh. An unchanged unique name reused for a different server can carry old scores and cooldowns. These keys only affect history. Live connections always use the current profile.

When upgrading from the previous web policy, activate the group once before refreshing subscriptions so its still-matching profile digests can migrate, including all eight time windows. Entries expire after 30 days without a probe. The history is shared by automatic and manual checks. Changing local networks does not reset it. Older download scores are ignored.
