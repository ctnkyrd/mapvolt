"""Reads the log that TEAM Engine writes for a run of an OGC test suite and prints a summary as JSON.

    python -I docker/ogc_summary.py result.xml

Every test of the suite is a <log> with a <starttest>, its own <request> elements, <message> elements for errors and an
<endtest result="n">. In this version of TEAM Engine 1 is a pass, 6 a failure with a message of its own, and 5 a
test that failed because one of its sub-tests did. A test counts as skipped when its result is 3 or 4.
"""
import json
import sys
import xml.etree.ElementTree as ET

CTL = "{http://www.occamlab.com/ctl}"
root = ET.parse(sys.argv[1]).getroot()
parent = {child: p for p in root.iter() for child in p}


def text(element):
    return " ".join((element.text or "").split()) if element is not None else ""


tests = []
for log in root.iter("log"):
    start, end = log.find("starttest"), log.find("endtest")
    if start is None or end is None:
        continue
    own_logs = [c for c in log if c.tag == "log"]
    requests = []
    for request in log.findall("request"):
        sent = request.find(CTL + "request")
        if sent is None:
            continue
        params = [(p.get("name"), (p.text or "")) for p in sent.findall(CTL + "param")]
        response = request.find("response")
        parser = response.find("parser") if response is not None else None
        requests.append({
            "url": text(sent.find(CTL + "url")),
            "method": text(sent.find(CTL + "method")),
            "query": "&".join(f"{k}={v}" for k, v in params),
            "parser": text(parser)[:200],
        })
    tests.append({
        "name": start.get("local-name"),
        "type": start.get("type"),
        "assertion": text(start.find("assertion")),
        "result": end.get("result"),
        "leaf": not own_logs,
        "messages": [text(m) for m in log.findall("message")],
        "requests": requests,
    })

counts = {}
for t in tests:
    counts[t["result"]] = counts.get(t["result"], 0) + 1
print(json.dumps({"tests": tests, "counts": counts}))
