"""Records the requests that OWSLib sends with its default settings, against a Mapvolt server, into recorded/.

    MAPVOLT_URL=http://127.0.0.1:8080 python -I python/record_owslib.py

The requests are the ones the library builds. The library is not changed; only the sending of a prepared request
is logged. The expectation of each request is written here by hand, from the specification.
"""
import json
import os
import pathlib
from importlib.metadata import version
from urllib.parse import urlsplit

import requests
from owslib.util import ServiceException
from owslib.wms import WebMapService

URL = os.environ["MAPVOLT_URL"].rstrip("/")
logged = []
original_send = requests.sessions.Session.send


def send(self, request, **kwargs):
    url = urlsplit(request.url)
    logged.append({
        "method": request.method,
        "path": url.path,
        "query": url.query,
        "headers": {k.lower(): v for k, v in request.headers.items() if k.lower() in ("accept", "user-agent")},
    })
    return original_send(self, request, **kwargs)


requests.sessions.Session.send = send


def take(name, settings, expect, action):
    logged.clear()
    try:
        action()
    except Exception as error:  # the library may fail on the answer, after it sent the request
        print(f"{name}: the library raised {type(error).__name__}")
    return [{"name": name, "settings": settings, **entry, "expect": expect} for entry in logged]


box = (3600000, 4800000, 3600256, 4800256)
requests_out = []
requests_out += take(
    "WebMapService(url), default version",
    "WebMapService(url + '/wms')",
    {"kind": "capabilities", "version": "1.1.1"},
    lambda: WebMapService(URL + "/wms"),
)
requests_out += take(
    "WebMapService(url, version='1.3.0')",
    "WebMapService(url + '/wms', version='1.3.0')",
    {"kind": "capabilities", "version": "1.3.0"},
    lambda: WebMapService(URL + "/wms", version="1.3.0"),
)
wms = WebMapService(URL + "/wms", version="1.3.0")
requests_out += take(
    "getmap with format image/png",
    "wms.getmap(layers=['compass'], styles=['default'], srs='EPSG:3857', bbox, size=(256, 256), format='image/png')",
    {"kind": "png"},
    lambda: wms.getmap(layers=["compass"], styles=["default"], srs="EPSG:3857", bbox=box, size=(256, 256), format="image/png"),
)
requests_out += take(
    "getmap with format image/png and transparent",
    "same, transparent=True",
    {"kind": "png"},
    lambda: wms.getmap(layers=["compass"], styles=["default"], srs="EPSG:3857", bbox=box, size=(256, 256), format="image/png", transparent=True),
)
requests_out += take(
    "getmap of a layer that does not exist",
    "wms.getmap(layers=['nosuchlayer'], ...)",
    {"kind": "error", "code": "LayerNotDefined", "contains": "nosuchlayer"},
    lambda: wms.getmap(layers=["nosuchlayer"], styles=[""], srs="EPSG:3857", bbox=box, size=(256, 256), format="image/png"),
)

out = pathlib.Path(__file__).resolve().parent.parent / "recorded" / f"owslib-{version('OWSLib')}.json"
out.write_text(json.dumps({
    "client": "OWSLib",
    "version": version("OWSLib"),
    "source": "recorded",
    "how": "The library ran in Python and built the requests; the sending of each prepared request was logged by wrapping requests.Session.send.",
    "document": "documents/clients.yaml",
    "requests": requests_out,
}, indent=2) + "\n")
print(f"{out.name}: {len(requests_out)} requests")
