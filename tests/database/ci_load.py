"""Puts a running server under load, so that a memory limit on its container means something.

16 clients ask for maps of two seed tables (50,000 points, and parcels) at sizes that differ, for a fixed time.
Usage: python3 -I ci_load.py <port> <seconds>. Ends with 1 if fewer than 100 maps arrived.
A server that refuses a map with 503 is fine here. Whether it is still alive afterwards is checked by the caller.
"""

import collections
import http.client
import random
import sys
import threading
import time

CLIENTS = 16
port, seconds = int(sys.argv[1]), float(sys.argv[2])
answers = collections.Counter()
end = time.time() + seconds


def client(seed):
    pick, connection = random.Random(seed), None
    while time.time() < end:
        side, width = pick.choice([256, 512, 1024, 2048]), pick.choice([1000, 10000, 50000])
        x, y = 3600000 + pick.uniform(0, 50000 - width), 4800000 + pick.uniform(-width, 10000)
        path = (
            "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=points,parcels&STYLES=,&CRS=EPSG:3857"
            f"&BBOX={x},{y},{x + width},{y + width}&WIDTH={side}&HEIGHT={side}&FORMAT=image/png"
        )
        try:
            connection = connection or http.client.HTTPConnection("127.0.0.1", port, timeout=60)
            connection.request("GET", path)
            answer = connection.getresponse()
            answer.read()
            answers[f"{answer.status} {answer.headers.get_content_type()}"] += 1
        except (OSError, http.client.HTTPException) as error:
            connection = None
            answers[type(error).__name__] += 1
            time.sleep(0.2)


threads = [threading.Thread(target=client, args=(number,)) for number in range(CLIENTS)]
for thread in threads:
    thread.start()
for thread in threads:
    thread.join()
print(dict(answers))
sys.exit(0 if answers["200 image/png"] >= 100 else 1)
