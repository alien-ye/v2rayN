"""Build a private offline E2E report using only Python 3.11+ standard library."""
import argparse
import csv
import datetime as dt
import json
import math
import statistics
from collections import Counter, defaultdict
from pathlib import Path


def read_lines(file):
    with file.open(encoding="utf-8-sig") as lines:
        for line in lines:
            if line.strip():
                try:
                    yield json.loads(line)
                except json.JSONDecodeError:
                    if line.endswith("\n"):
                        raise
                    # The worker may still be appending the last record.


def parse(value):
    return dt.datetime.fromisoformat(value)


def identity(row, exit_name):
    return row["Subscription"], row["Node"], exit_name


def build(root, catalog=(), snapshot=None):
    history = root / "e2e-history"
    usage = list(read_lines(root / "e2e-usage.jsonl")) if (root / "e2e-usage.jsonl").exists() else []
    routes, aliases, nodes = {}, defaultdict(set), {}
    periods = defaultdict(list)
    counts, minutes = Counter(), Counter()
    domains = defaultdict(Counter)
    evidence, switches = [], []
    slots = {}
    labels = ["平时", "高峰"]
    events, probes, comparisons = [], [], []
    previous_round = None

    def register(row, exit_name):
        tag = row["Tag"]
        routes[tag] = row
        aliases[identity(row, exit_name)].add(tag)
        nodes[tag] = [row["Subscription"], row["Node"], row["PolicyGroup"], exit_name]

    for row in catalog:
        if row["active"]:
            register(row, row["Exit"])
            slots[row["Tag"]] = row["slots"]

    for file in sorted(history.glob("rounds-*.jsonl")):
        for entry in read_lines(file):
            for row in entry.get("Catalog") or []:
                register(row, entry["Exit"])
            for sample in entry["Samples"]:
                register(sample["Route"], entry["Exit"])
            if entry["Outcome"] != "Complete":
                continue
            events.append(entry["At"])
            # Fixed local periods keep the two cohorts comparable across settings edits.
            peak = int(parse(entry["At"]).hour >= 18)
            shadow = entry.get("Shadow") or {}
            health = entry.get("Health") or {}
            signals = {x["Tag"]: x for x in shadow.get("Samples", [])}
            if previous_round:
                prev, comparison = previous_round
                gap = (parse(entry["At"]) - parse(prev["At"])).total_seconds()
                if (0 < gap <= 600 and prev.get("Session") and prev["Session"] == entry.get("Session")
                        and prev["Exit"] == entry["Exit"]):
                    observed = {x["Route"]["Tag"]: x["Timing"] for x in entry["Samples"]}
                    for index, key in enumerate(("After", "ScoreChoice", "EmaChoice")):
                        choice = prev["After"] if key == "After" else prev["Shadow"].get(key)
                        t = observed.get(choice)
                        if t:
                            comparison[-3+index] = t["Cost"] if t["Success"] else "失败"
            previous_round = None
            if shadow:
                tail = shadow.get("Tail") or {}

                def node(tag):
                    return nodes[tag][1] if tag in nodes else tag

                comparison = [entry["At"][:19], shadow.get("HistoryStatus"), health.get("Global"),
                              (shadow.get("GuardedEvidence") or {}).get("State"),
                              (shadow.get("MixedEvidence") or {}).get("State"),
                              node(entry["Before"]), node(entry["After"]), node(shadow.get("ScoreChoice")),
                              node(shadow.get("EmaChoice")), shadow.get("MarginMs"), tail.get("ThresholdMs"),
                              tail.get("Hits"), tail.get("WouldRecheck"), tail.get("WouldBypassHold"),
                              entry["After"], shadow.get("ScoreChoice"), shadow.get("EmaChoice"), None, None, None]
                comparisons.append(comparison)
                previous_round = entry, comparison
            for sample in entry["Samples"]:
                tag = sample["Route"]["Tag"]
                timing = sample["Timing"]
                periods[tag, peak].append(timing)
                decision = entry.get("Decision") or {}
                ranking = decision.get("Ranked", [])
                baseline = sample.get("Reference") or {}
                signal = signals.get(tag, {})
                scoring = sample.get("Scoring") or {}
                reference = signal.get("History") or {}
                status = ("OK" if timing["Success"] else "Timeout" if timing["TimedOut"]
                          else f"Proxy {timing['ProxyStatus']}" if timing["ProxyStatus"]
                          else f"HTTP {timing['HttpStatus']}" if timing["HttpStatus"] else "Failed")
                probes.append([entry["At"][:19], *nodes[tag][:3], tag == entry["Before"], tag == entry["After"],
                               tag in (entry.get("Updated") or []), status, timing["FirstMs"], timing["RepeatMs"],
                               timing["ThirdMs"] or None, timing["Cost"] if timing["Success"] else None,
                               sample["Score"], sample["JitterMs"], baseline.get("Cost"), baseline.get("Jitter"),
                               ranking.index(tag)+1 if tag in ranking else None, timing["Retried"],
                               decision.get("Reason"), tag, signal.get("EmaMs"), (reference.get("Center") or {}).get("Cost"),
                               (signal.get("Guarded") or {}).get("Cost"), (signal.get("Mixed") or {}).get("Cost"),
                               signal.get("FirstRatio"), signal.get("WarmRatio"), reference.get("Samples"),
                               reference.get("Buckets"), tag in entry.get("Verification", []),
                               timing.get("FourthMs") or None, scoring.get("Cost"), scoring.get("WarmMs"),
                               scoring.get("ColdSpike")])
                counts[tag, "featured"] += int(tag in (entry.get("Updated") or []))
                counts[tag, "selected"] += int(tag == entry["After"])
            e = entry.get("Evidence") or {}
            flags = [name for name in ("Slow", "Noisy", "Failing", "Inconclusive") if e.get(name)]
            if e.get("TrippedProviders", 0) >= 2:
                flags.append("Trips")
            if entry.get("TrafficStall"):
                flags.append("TrafficStall")
            evidence.append([entry["At"][:19], entry["InitialState"], e.get("State"), e.get("Comparable"),
                             e.get("Failed"), e.get("LatencyRatio"), e.get("JitterRatio"), " ".join(flags),
                             e.get("BadVotes"), e.get("GoodVotes"), e.get("Refresh"),
                             (entry.get("Decision") or {}).get("Reason"), entry["Before"], entry["After"],
                             health.get("Global"), health.get("Active"), health.get("Availability"),
                             health.get("BaselineMs"), health.get("DegradedRounds"), health.get("Total"),
                             health.get("Failed"), health.get("Unreferenced"), health.get("FailedProviders"),
                             health.get("Timeouts"), health.get("ProxyErrors"), health.get("SoftFailures"),
                             health.get("Votes"), health.get("Alert"), health.get("EpisodeActive"),
                             health.get("SuccessfulProviders"), health.get("RawTotal"), health.get("RawFailed"),
                             health.get("Rechecked"), len(entry.get("HealthChecks") or [])])

    def match(row, exit_name):
        key = identity(row, exit_name)
        tag = row["Tag"]
        if tag not in routes and len(aliases[key]) == 1:
            tag = next(iter(aliases[key]))
        nodes.setdefault(tag, [row["Subscription"], row["Node"], row["PolicyGroup"], exit_name])
        return tag

    gaps = 0
    previous = {}
    for event in usage:
        events.append(event["At"])
        a = previous.get(event["Session"])
        previous[event["Session"]] = event
        if event["To"] and event["Event"] in ("Start", "Switch"):
            tag = match(event["To"], event["Exit"])
            counts[tag, "entries"] += 1
            switches.append([event["At"][:19], event["Reason"], (event["From"] or {}).get("Node"),
                             *nodes[tag], event["To"]["Tag"]])
        if not a or not a["To"] or a["To"] != event["From"]:
            continue
        start, end = parse(a["At"]), parse(event["At"])
        if (end - start).total_seconds() > 130:
            gaps += 1
            continue
        tag = match(a["To"], a["Exit"])
        while start < end:
            peak = int(start.hour >= 18)
            stop = min(end, start.replace(hour=0, minute=0, second=0, microsecond=0)
                       + dt.timedelta(hours=24 if peak else 18))
            minutes[tag, peak] += (stop - start).total_seconds() / 60
            start = stop

    def traffic(entry):
        events.append(entry["At"])
        for item in entry["Items"]:
            tag = item["Tag"]
            if tag == "direct":
                nodes[tag] = ["直连", "直连", "", ""]
            elif item.get("Route"):
                tag = match(item["Route"], entry["Exit"])
            elif tag not in nodes:
                nodes[tag] = ["未匹配", tag, "", ""]
            host = item["Host"] or "（无域名）"
            rec = domains[host, tag]
            for field in ("Connections", "Up", "Down"):
                rec[field] += item[field]
                counts[tag, field] += item[field]
            rec["last"] = entry["At"][:19]

    files = sorted(history.glob("traffic-*.jsonl"))
    for file in files:
        for entry in read_lines(file):
            traffic(entry)
    if snapshot and not files:
        traffic(snapshot)

    node_rows, perf, mapping = [], [], []
    subs = defaultdict(Counter)
    for tag, info in nodes.items():
        traffic_fields = [counts[tag, k] for k in ("Connections", "Up", "Down")]
        normal, peak = (minutes[tag, k] for k in range(2))
        node_rows.append([*info, round(normal + peak, 2), round(normal, 2), round(peak, 2),
                          counts[tag, "entries"], counts[tag, "featured"] if evidence else None, counts[tag, "selected"] if evidence else None,
                          *traffic_fields, tag])
        totals = subs[info[0]]
        totals.update(dict(nodes=1, used=int(normal + peak > 0), normal=normal, peak=peak,
                           connections=traffic_fields[0], up=traffic_fields[1], down=traffic_fields[2]))
        mapping.append([*info, tag, (routes.get(tag) or {}).get("Monthly")])
        for k in range(2):
            data = periods[tag, k]
            if data:
                costs = sorted(t["Cost"] for t in data if t["Success"])
                n, rate = len(data), len(costs) / len(data)
                source = "逐轮"
            else:
                valid = [h for i, h in enumerate(slots.get(tag, [])) if h and (i >= 6) == bool(k)]
                costs = sorted(x for h in valid for x in json.loads(h["Window"] or "[]") if x > 0)
                n = sum(h["Samples"] for h in valid)
                if not n:
                    continue
                rate = sum(h["Reliability"] * h["Samples"] for h in valid) / n
                source = "旧窗口"
            median = statistics.median(costs) if costs else None
            p90 = costs[math.ceil(len(costs) * .9)-1] if costs else None
            mad = statistics.median(abs(x - median) for x in costs) if costs else None
            score = (median + mad) / max(.2, rate) if len(costs) >= 5 and rate >= .8 else None
            perf.append([labels[k], *info[:3], n, len(costs), round(rate * 100, 1), median, p90, mad,
                         score, round(minutes[tag, k], 2), source, tag])
    perf.sort(key=lambda r: (r[0], r[10] if r[10] is not None else math.inf))
    node_rows.sort(key=lambda row: -row[4])
    sub_rows = [[sub, d["nodes"], d["used"], round(d["normal"], 2), round(d["peak"], 2),
                 d["connections"], d["up"], d["down"]] for sub, d in subs.items()]
    domain_rows = [[host, *nodes[tag][:3], rec["Connections"], rec["Up"], rec["Down"], rec["last"], tag]
                   for (host, tag), rec in domains.items()]
    domain_rows.sort(key=lambda row: -row[6])
    tables = {
        "nodes": ("节点使用", "订阅 节点 策略组 落地 总分钟 平时分钟 高峰分钟 启用次数 抽中且精选轮 选中轮 连接数 上传B 下载B 标签", node_rows),
        "performance": ("分时表现", "时段 订阅 节点 策略组 探测数 保留成功数 可靠度% P50毫秒 P90毫秒 MAD毫秒 参考分 选中分钟 来源 标签", perf),
        "subscriptions": ("订阅汇总", "订阅 线路数 有选中时长 平时分钟 高峰分钟 连接数 上传B 下载B", sub_rows),
        "domains": ("域名归属", "域名 订阅 节点 策略组 连接数 上传B 下载B 最近观测 标签", domain_rows),
        "mapping": ("节点映射", "订阅 节点 策略组 落地 标签 月付", mapping),
        "switches": ("启用与切换", "时间 原因 原节点 订阅 节点 策略组 落地 当时标签", switches[::-1]),
        "probes": ("逐轮测速", "时间 订阅 节点 策略组 测前选中 测后选中 精选 状态 首次ms 二次ms 三次ms 综合ms 排序分 抖动ms 基线ms 基线抖动 排名 重试 选路依据 标签 EMA毫秒 分段基线 修正基线 混合基线 首次比 复用比 历史样本 时间桶 复核候选 四次ms 对照耗时ms 对照复用ms 首次尖峰", probes[::-1]),
        "evidence": ("拥堵证据", "时间 初始 结果 可比 失败 延迟比 抖动比 信号 拥堵票 恢复票 补测 选路依据 之前 之后 全局 测前线路 抽测可用性 短期基线 劣化轮 非软样本 硬失败 无基线失败 失败订阅 超时 代理错误 软失败 失败票 告警 故障持续 成功订阅 全批非软 全批硬失败 同批复核 仅诊断", evidence[::-1]),
        "shadow": ("后台对照", "时间 历史状态 全局 修正判定 混合判定 测前 实际 评分建议 EMA建议 门槛ms 长尾线ms 尖峰数 建议复测 模拟绕过保持 实际标签 评分标签 EMA标签 下轮实际ms 下轮评分ms 下轮EMAms", comparisons[::-1])
    }
    span = f"{min(events)[:16]} — {max(events)[:16]}" if events else "暂无记录"
    scope = f"当前连接快照 {snapshot['At'][:19]}" if snapshot and not files else "本地采样记录" if files else "暂无连接样本"
    return tables, f"{span}　·　使用时长剔除 {gaps} 段长间隔　·　{scope}"


PAGE = """<!doctype html><html lang="zh-CN"><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'">
<title>E2E · 选路矩阵</title>
<style>
*{box-sizing:border-box}body{margin:auto;padding:3vw;background:#eff3f6;color:#16304b;font:15px/1.6 system-ui}
header{background:#113448;color:white;border-radius:18px;padding:24px}h1{margin:0 0 6px}small{color:#8feacc}
nav{display:flex;gap:6px;flex-wrap:wrap;margin:18px 0}button,input{padding:9px 14px;border-radius:9px;
background:white;font:inherit;border:1px solid #c7d4df;color:inherit}button,th{cursor:pointer}
button.active{background:#007a70;color:white}input{width:min(400px,85%)}#hint{margin:12px 0;color:#4c6074}
section{overflow:auto;max-height:65vh;border-radius:12px}table{border-spacing:0;width:100%;background:white;
font-variant-numeric:tabular-nums;white-space:nowrap;text-align:right}td,th{padding:9px;border-bottom:1px solid #edf0f4}
td:first-child,th:first-child,td:nth-child(2){text-align:left}th{position:sticky;top:0;background:#204659;color:white}
tr:nth-child(even){background:#f7fafc}tr:hover{background:#dcf6ee}strong{color:#007a70}details{margin-top:16px}
</style>
<header><small>PRIVATE　 /　 LOCAL E2E</small><h1>选路矩阵</h1><div id="span"></div></header>
<nav></nav><input id="filter" placeholder="搜索节点、订阅、时段或域名">　<strong id="count"></strong>
<div id="hint"></div><section><table><thead></thead><tbody></tbody></table></section>
<details><summary>统计口径和局限</summary>
<p>按本地 18–24 点划分高峰，便于跨版本比较。动态拥堵见拥堵证据。使用时间从同一会话相邻记录累加，含空闲，跳过超过 130 秒的空白。启用次数包含启动和切入。先匹配标签，旧标签仅在订阅、别名和落地唯一匹配时合并。</p>
<p>旧窗口只保留各三小时时段最近的成功值，可靠度为按累计样本加权的平滑估计。逐轮记录按实际成功数计算。参考分为（中位数 + MAD）除以可靠度，越低越好。至少 5 个保留成功值且可靠度达到 80% 才打分。用于分析，不等于实时选路分。</p>
<p>连接数按首次观测计，采样会漏掉短连接，会话重启可能重计。流量按首见累计量加后续增量，归属连接实际标签。快照只统计当时仍活跃的连接。无域名时不反查 IP。域名可能来自后台程序，不代表主动访问。报告包含私人信息，请勿公开。</p></details>
<script>
const [tables,span]=__DATA__;
const $=s=>document.querySelector(s);
$('#span').textContent=span;
const hints={nodes:'默认按选中分钟排序。抽中且精选轮仅计算该节点参与测速且轮末在精选池中的次数。',
performance:'搜索“平时”或“高峰”。默认按各时段参考分升序，点击表头可重新排序。',
subscriptions:'包含历史有记录的线路。直连单列。',domains:'按下载字节排序。点击连接数可查看活跃连接最多的域名。',
mapping:'标签对应 sing-box 日志中的双跳出站。空白月付表示缺少计费标记。',
switches:'按最近时间优先展示。Initial 表示启动，Confirmed 表示复测确认。',
probes:'点击表头排序。每条线路每轮一行，重试后取最后一次结果。对照耗时不参与选路。全部尝试保留在原始 JSONL 文件中。',
shadow:'评分与 EMA 建议仅比较本批排序和即时优势。下轮三列取同会话 10 分钟内紧接的完整轮次，空白表示没有共同观测，失败单列标记。',
evidence:'告警仅在首次确认时标记。仅诊断的复核不进入选路和评分。Inconclusive 表示证据不足。Slow、Noisy、Failing、Trips 分别表示延迟、抖动、失败率和业务熔断信号。'};
let rows,idx,sign;
function render(){
 const q=$('#filter').value.toLowerCase().trim();
 const filtered=rows.filter(r=>!q||r.join(' ').toLowerCase().includes(q));
 $('#count').textContent=filtered.length+' / '+rows.length;
 const body=$('tbody');body.replaceChildren();
 if(filtered.length>500)$('#count').textContent+='（显示前 500 条，完整数据见 CSV）';
 for(const r of filtered.slice(0,500)){const tr=body.insertRow();for(const v of r){
 tr.insertCell().textContent=v==null?'—':typeof v==='boolean'?(v?'是':'否'):typeof v==='number'?+v.toFixed(2):v;}}
}
for(const [key,[name,cols,data]] of Object.entries(tables)){
 const b=document.createElement('button');b.textContent=name;$('nav').append(b);
 b.onclick=()=>{
 $('nav .active')?.classList.remove('active');b.classList.add('active');$('#filter').value='';
 $('#hint').textContent=hints[key];rows=data.slice();idx=-1;
 $('thead').replaceChildren();const tr=$('thead').insertRow();
 cols.split(' ').forEach((label,i)=>{const th=document.createElement('th');tr.append(th);th.textContent=label;
 th.onclick=()=>{sign=idx===i?-sign:1;idx=i;rows.sort((a,b)=>a[i]==null?+(b[i]!=null):b[i]==null?-1:
 sign*(typeof a[i]==='number'?a[i]-b[i]:String(a[i]).localeCompare(String(b[i]))));render();};});render();};
}
$('#filter').oninput=render;$('nav button').click();
</script></html>"""


def export(out, tables, span):
    out.mkdir(mode=0o700, parents=True, exist_ok=True)
    data = json.dumps([tables, span], ensure_ascii=False, allow_nan=False).replace("<", "\\u003c")
    (out / "matrix.html").write_text(PAGE.replace("__DATA__", data), encoding="utf-8")

    def safe(value):
        if isinstance(value, str) and value.lstrip().startswith(("=", "+", "-", "@")):
            return "'" + value
        return value

    for key, (_, headers, rows) in tables.items():
        with (out / (key + ".csv")).open("w", encoding="utf-8-sig", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(headers.split())
            for row in rows:
                writer.writerow(map(safe, row))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("config", type=Path, help="guiConfigs folder")
    parser.add_argument("output", type=Path, help="Private output folder")
    parser.add_argument("--catalog", type=Path, help="Optional legacy slot export")
    parser.add_argument("--snapshot", type=Path, help="Optional single sanitized traffic snapshot")
    args = parser.parse_args()
    catalog = json.loads(args.catalog.read_text(encoding="utf-8-sig")) if args.catalog else []
    snapshot = json.loads(args.snapshot.read_text(encoding="utf-8-sig")) if args.snapshot else None
    tables, span = build(args.config, catalog, snapshot)
    export(args.output, tables, span)
    print({k: len(v[2]) for k, v in tables.items()})
