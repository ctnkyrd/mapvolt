"""QGIS draws one layer without a login, with a saved Basic login and with a saved "API header" login.

Run by docker/qgis-keys.mjs inside the QGIS image. Environment: MAPVOLT is the address of the server, KEY an invented
access key, HOME the folder that the caller searches afterwards. Prints one line "RESULT {json}" at the end.
"""
import json
import os

from qgis.core import (Qgis, QgsApplication, QgsAuthMethodConfig, QgsCoordinateReferenceSystem, QgsMapSettings,
                       QgsMapRendererSequentialJob, QgsRasterLayer, QgsRectangle)
from qgis.PyQt.QtCore import QSize

base = os.environ["MAPVOLT"].rstrip("/")
key = os.environ["KEY"]

app = QgsApplication([], False)
app.initQgis()
auth = QgsApplication.authManager()
auth.setMasterPassword("invented-master-password", True)


def login(method, values):
    config = QgsAuthMethodConfig()
    config.setName(method)
    config.setMethod(method)
    config.setConfigMap(values)
    auth.storeAuthenticationConfig(config)
    return config.id()


def draw(name, authcfg, shift):
    uri = f"crs=EPSG:3857&dpiMode=7&format=image/png&layers=compass&styles=default&url={base}/wms?"
    layer = QgsRasterLayer((f"authcfg={authcfg}&" if authcfg else "") + uri, name, "wms")
    result = {"valid": layer.isValid(), "errors": [] if layer.isValid() else [layer.error().message()]}
    if layer.isValid():
        settings = QgsMapSettings()
        settings.setLayers([layer])
        settings.setDestinationCrs(QgsCoordinateReferenceSystem("EPSG:3857"))
        # Another box for each drawing, so that no drawing is served from the cache of the one before.
        settings.setExtent(QgsRectangle(3600000 + shift, 4800000, 3600256 + shift, 4800256))
        settings.setOutputSize(QSize(256, 256))
        job = QgsMapRendererSequentialJob(settings)
        job.start()
        job.waitForFinished()
        result["errors"] = [e.message for e in job.errors()]
    return result


result = {"qgis": Qgis.version(), "anonymous": draw("anonymous", None, 0)}
result["basic"] = draw("basic", login("Basic", {"username": "anyname", "password": key}), 16)
result["bearer"] = draw("bearer", login("APIHeader", {"Authorization": "Bearer " + key}), 32)
print("RESULT " + json.dumps(result), flush=True)
app.exitQgis()
