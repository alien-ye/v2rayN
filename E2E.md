# Automatic E2E routing for sing-box

This fork targets v2rayN 7.25.6 **Avalonia Desktop**. Automatic mode uses the top-level policy group's existing subscription exit. Configure it once.

1. Set the subscription's **Next proxy** to the unique remarks of an individual exit. Leave **Previous proxy** empty and full configuration templates off.
2. Edit the top-level **Policy group**. Keep the child groups and their subscription filters. Choose **sing_box** as the core.
3. Set **Policy group type** to **E2E auto test and select** and confirm. Activate that group. The setting persists across restarts.
4. Watch the Messages panel for E2E results. It shows the selected front → exit, latency, routes checked and available download samples. Change the policy back to **Least ping** to stop automatic E2E selection.

简体中文操作：在最外层策略组中保留原有子组，使用 **sing_box**，把 **策略组类型** 改为 **E2E 自动测速与选路**，保存并启用该组。程序沿用所在订阅的固定落地，启动后自动测、自动切换，在“信息”中查看结果。切回“最低延迟”即可关闭。

## Automatic operation

- At core startup, the client expands the nested groups, interleaves their eligible fronts, removes duplicates and creates one route per front through the same exit. A missing or ambiguous exit prevents activation. Reload the core to pick up membership changes.
- Once the controller is ready, the first round runs automatically. Each round checks the active route plus up to eight candidates. The client waits five minutes after each round. It avoids a parallel full-group URL test.
- At startup, roughly every 15 minutes and when the active latency check fails, the client samples up to two routes sequentially, reading up to 1 MiB each. Regular sampling can read about 192 MiB per day. Restarts, failure checks, HTTP probes, buffering and protocol overhead can add traffic. Configure the speed test URLs to use a lightweight successful HTTP response and a download file of at least 64 KiB.
- The active front always gets checked, including during cooldown. The other download slot rotates toward the least recently sampled candidate. The current result must include a successful download to win. A healthy route changes only with a five-point advantage and at least ten minutes since the last switch. A failed active check allows immediate failover to a verified candidate. If all probes fail, the selector stays put.
- Probes enter the running core on a separate authenticated loopback port. They use the same two-hop outbounds as normal proxy traffic. New connections use the selected route without a core restart. Existing connections may stay on the previous route. The selector does not change direct routing rules.
- A core reload cancels the old worker. A manual selector change during a round cancels that round's switch. To take permanent manual control, disable the automatic policy.

## Manual tests for individual profiles

1. Select one or more individual front proxies in the server list.
2. Right-click and choose **Incremental E2E speed test…** (简体中文 **E2E 增量测速…**).
3. Choose **Choose fixed exit** (**选择固定落地**) and select a single exit, such as your VPS.
4. Click **Test routes** (**开始测速**). Repeat with the same selection to rotate through more candidates.

Each test sends traffic through the selected front and exit, in that order, to the URLs in the speed test settings. The front profile determines the core. Both profiles must work with that core. Groups, custom profiles, the exit itself and incompatible candidates are excluded. Subscription-level proxy wrappers are ignored. The test leaves your active connection and normal node speed columns alone.

### Reading the results

- Delay measures the time from starting the request to receiving the HTTP response headers, including connection setup. The test requires an HTTP success response and does not follow redirects.
- Speed is the average MB/s from request start over up to 4 MiB of response data. Use a URL serving a static file of at least 64 KiB. This short sample includes startup costs. Network overhead and buffering can add traffic beyond the measured bytes.
- A dash means the download was skipped. Only a successful download in the current round can earn a recommendation. The result applies to the configured targets. To use a recommended route, configure the same two hops in the same order.

### Manual sampling

Up to three recent leaders retain a spot. Unmeasured and least recently tested routes fill the remaining slots up to nine. Of the reachable routes, the previous leader and one candidate with the oldest download measurement get serial download checks. Latency breaks ties. The first round uses the quickest responses.

## Scoring and local history

The score weights recent reliability (40%), smoothed latency (30%) and sampled throughput (30%). Latency and reliability give the newest observation 30% weight. After two consecutive failures a route rests for ten minutes. Scores and speed bonuses expire after one hour. The local SQLite table keeps rolling statistics for 30 days, keyed by both profiles, core and test URLs. Changing local networks does not reset the history.
