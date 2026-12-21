# Incremental E2E speed test

This fork adds a manual test to the **Avalonia Desktop** client based on v2rayN 7.25.6.

1. Select one or more individual front proxies in the server list.
2. Right-click and choose **Incremental E2E speed test…** (简体中文 **E2E 增量测速…**).
3. Choose **Choose fixed exit** (**选择固定落地**) and select a single exit, such as your VPS.
4. Click **Test routes** (**开始测速**). Repeat with the same selection to rotate through more candidates.

Each test sends traffic through the selected front and exit, in that order, to the URLs in the speed test settings. The front profile determines the core. Both profiles must work with that core. Groups, custom profiles, the exit itself and incompatible candidates are excluded. Subscription-level proxy wrappers are ignored. The test leaves your active connection and normal node speed columns alone.

## Reading the results

- Delay measures the time from starting the request to receiving the HTTP response headers, including connection setup. The test requires an HTTP success response and does not follow redirects.
- Speed is the average MB/s from request start over up to 4 MiB of response data. Use a URL serving a static file of at least 64 KiB. This short sample includes startup costs. Network overhead and buffering can add traffic beyond the measured bytes.
- A dash means the download was skipped. Only a successful download in the current round can earn a recommendation. The result applies to the configured targets. To use a recommended route, configure the same two hops in the same order.

## How each round works

Up to three recent leaders retain a spot. Unmeasured and least recently tested routes fill the remaining slots up to nine. Of the reachable routes, the previous leader and one candidate with the oldest download measurement get serial download checks. Latency breaks ties. The first round uses the quickest responses.

The score weights recent reliability (40%), smoothed latency (30%) and sampled throughput (30%). Latency and reliability give the newest observation 30% weight. After two consecutive failures a route rests for ten minutes. Scores and speed bonuses expire after one hour. The local SQLite table keeps rolling statistics for 30 days, keyed by both profiles, core and test URLs. Changing local networks does not reset the history.
