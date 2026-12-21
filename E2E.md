# Automatic web routing for sing-box

This fork targets v2rayN 7.25.6 **Avalonia Desktop**. Configure the outer group once. The automatic policy runs while that group is active.

1. Set the subscription’s **Next proxy** to the unique remarks of one exit. Leave **Previous proxy** empty and full configuration templates off.
2. Edit the top-level **Policy group**. Keep the child groups and their subscription filters. Choose **sing_box** as the core.
3. Set **Policy group type** to **E2E auto test and select** and activate the group. The setting persists across restarts.
4. Watch **Messages** for the current front → exit, first and follow-up response times, number checked / total, number cooling down, and occasional small resource timings. Select **Least ping** to disable this policy before returning to an unmodified client.

在最外层策略组中保留原有子组，使用 **sing_box**，把 **策略组类型** 改为 **E2E 自动测速与选路**，保存并启用该组。程序沿用所在订阅的唯一固定落地，启动后自动测、自动切换。可在“信息”中查看首请求、后续请求、抽测数量和冷却数量。两条链路表现接近时，会通过同一落地访问 Cloudflare 的小资源，比较加载时间。切回“最低延迟”即可关闭。

## What gets measured

- The normal probe sends two requests through one HTTP client per route. The first includes connection setup. The second can reuse the connection if the server keeps it open. The total timeout is five seconds. Use an HTTPS latency URL ending in 204 that returns HTTP 204. Other paths use HEAD and require a successful response. Redirects are disabled. Neither request reads a response body.
- For a short series of page requests, the estimate weights the first response 20% and the follow-up 80%. It approximates one initial request and four subsequent requests using two actual observations. Response time alone cannot measure bandwidth.
- Automatic mode can compare two close finalists at most once every 15 minutes per running worker. Each uses the same exit to request one warm-up byte and then 16 KiB from https://speed.cloudflare.com/__down with the bytes query parameter. The test measures time through completion of the second request. It skips a failed or unexpected response. A comparison costs 32 KiB plus two bytes of response bodies, at most about 3 MiB in 24 hours of uninterrupted operation. HTTP, TLS, proxy and other transport overhead are additional. Restarting the core resets the timer.
- The resource comparison measures one small object at one service. It does not reproduce browser rendering, parallel requests, site-specific routing or sustained bulk throughput. Neither mode uses the configured bulk download file.

## How the automatic policy works

- At core startup the client expands nested groups, interleaves eligible fronts from different groups, removes duplicates and creates a route per front through the same exit. A missing or ambiguous exit prevents activation. Reload the core to pick up membership changes.
- The first round starts once the controller is ready. Regular rounds wait five minutes after the previous check. Each checks the active route and up to eight others with concurrency two. Two slots favor leaders and two rotate through the next twelve. One slot rechecks an overdue route, with a bounded preference for previous good performance. One rechecks a first strike. Unused slots explore the least recently checked routes. The core runs no competing full-group URL test.
- Each local three-hour window has its own history across days. An unseen window uses overall history to prioritize probes. Each entry stores the last five successful costs, their median and median absolute deviation, plus a success rate updated with 25% weight on the latest result. The ranking averages the live cost with the median plus deviation adjusted for reliability. Only routes that succeed now can win.
- A strike means failure or a live cost exceeding both 1.65 times the second fastest successful cost and that cost plus 60 ms. Two consecutive strikes trigger 15 minutes of cooldown. Further strikes double the wait through 30 minutes, 1, 2, 4, 8, 16 and 32 hours, capped at 48 hours. Expiry makes a route eligible for a recovery slot. A good probe clears strikes. Failure backoff spans time windows. Slow responses are penalized within their window. The active route is always checked.
- A normal switch requires the same candidate to win twice. Its advantage in both live and adjusted costs must reach the largest of 12 ms, 15% of the active cost and 1.5 times the sum of the two deviations. A quick confirmation checks just the pair after ten seconds. Healthy switches have a 15-minute minimum hold.
- For a close pair with history, three small resource comparisons within an hour must all favor the same candidate. Median savings must cover a similar jitter margin plus any disadvantage in the adjusted response score. The pair history resets when either route or the time window changes.
- If the active check fails, it gets one fresh retry. A second failure allows immediate failover to a verified alternative. All-failed rounds leave the selector and reliability scores unchanged. The worker can retry after 30 seconds and try one cooling route. Only one quick follow-up runs per regular round.
- Probes use a separate authenticated loopback port on the running core and the same two-hop outbounds as normal proxy traffic. New proxied connections use the chosen route. Existing connections may stay on their previous route. Direct routing rules stay intact. Reloading cancels the old worker and resets confirmation and hold timers. A manual selector change during measurement takes precedence.

## Manual checks and storage

For a one-off check, select individual fronts and right-click **Incremental E2E speed test…** (**E2E 增量测速…**). Choose **Choose fixed exit** (**选择固定落地**), select an individual exit and click **Test routes** (**开始测速**). Up to nine routes are tested serially, using only the latency URL. This leaves the active selector and standard speed columns unchanged. The front determines the core. Both profiles must work with it. Subscription wrappers are ignored in this dialog.

The local SQLite table E2eWebHistory is keyed by a digest of the two profiles, core and latency URL plus an optional time window.

For subscribed profiles, a unique name within the same subscription and protocol survives replacement of internal IDs, credentials and addresses. Matching normalizes Unicode, whitespace and case, preserving numbers and region labels. Duplicate names require matching host and port. Ambiguous or unnamed profiles and manual entries use their full profile. A new or renamed node starts fresh. An unchanged unique name reused for a different server can carry old scores and cooldowns. These keys only affect history. Live connections always use the current profile.

When upgrading from the previous web policy, activate the group once before refreshing subscriptions so its still-matching profile digests can migrate, including all eight time windows. Entries expire after 30 days without a probe. The history is shared by automatic and manual checks. Changing local networks does not reset it. Older download scores are ignored.
