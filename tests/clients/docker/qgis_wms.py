"""QGIS through PyQGIS, without a screen, against a Mapvolt server. Run by docker/qgis.mjs inside the QGIS image.

Environment: MAPVOLT is the address of the server, MODE is "test" or "demo", OUT is the folder for pictures.
The layer is added with the settings that the "Add WMS layer" dialog of QGIS puts in the source of a layer when the
user changes nothing: dpiMode 7 (all), the first format, the first style, the CRS of the layer. Prints one line
"RESULT {json}" at the end.
"""
import json
import os
import sys

from qgis.core import (Qgis, QgsApplication, QgsMapRendererParallelJob, QgsMapSettings, QgsRasterLayer,
                       QgsRectangle, QgsCoordinateReferenceSystem)
from qgis.PyQt.QtCore import QSize
from qgis.PyQt.QtGui import QColor

base = os.environ["MAPVOLT"].rstrip("/")
mode = os.environ.get("MODE", "test")
out = os.environ.get("OUT", "/out")

app = QgsApplication([], False)
app.initQgis()
log = []
app.messageLog().messageReceived.connect(lambda message, tag, level: log.append({"tag": tag, "level": int(level), "message": message}))


def wms_layer(name, layers, styles="default", fmt="image/png", crs="EPSG:3857"):
    uri = f"crs={crs}&dpiMode=7&format={fmt}&layers={layers}&styles={styles}&url={base}/wms?"
    return QgsRasterLayer(uri, name, "wms")


def draw(layers, extent, size, path, background="white", crs="EPSG:3857"):
    settings = QgsMapSettings()
    settings.setLayers(layers)
    settings.setDestinationCrs(QgsCoordinateReferenceSystem(crs))
    settings.setExtent(extent)
    settings.setOutputSize(QSize(*size))
    settings.setOutputDpi(96)
    settings.setBackgroundColor(QColor(background))
    job = QgsMapRendererParallelJob(settings)
    job.start()
    job.waitForFinished()
    job.renderedImage().save(path)
    app.processEvents()  # the message log of the render thread arrives by a queued signal
    return [e.message for e in job.errors()]


result = {"qgis": Qgis.version()}

if mode == "test":
    compass = wms_layer("compass", "compass")
    result["compass_valid"] = compass.isValid()
    result["compass_error"] = compass.error().message()
    result["compass_extent"] = compass.extent().toString(1) if compass.isValid() else None
    result["compass_crs"] = compass.crs().authid()
    if compass.isValid():
        # The box of the seed example: 256 x 256 map units on 256 x 256 pixels, one unit a pixel.
        result["draw_errors"] = draw([compass], QgsRectangle(3600000, 4800000, 3600256, 4800256), (256, 256), f"{out}/compass.png")

    # The same box in degrees, by ST_Transform of PostGIS 3.7.0. QGIS takes it east first and asks north first where it has to.
    result["degrees"] = {}
    for name, crs in (("EPSG:4326", "EPSG:4326"), ("CRS:84", "OGC:CRS84")):  # the name in WMS, the name in QGIS
        layer = wms_layer(name, "compass", crs=name)
        box = QgsRectangle(32.33935022830277, 39.5447121794509, 32.34164991543012, 39.54648550985632)
        errors = draw([layer], box, (256, 256), f"{out}/{name.replace(':', '')}.png", crs=crs)
        result["degrees"][name] = {"valid": layer.isValid(), "crs": layer.crs().authid(), "errors": errors}

    # A layer name the server does not know. QGIS checks the names against the Capabilities by itself.
    wrong = wms_layer("wrong", "nosuchlayer", "")
    result["wrong_valid"] = wrong.isValid()
    result["wrong_error"] = wrong.error().message()

    # Errors that only the server can find, because QGIS does not know the style or the format from a saved project:
    # QGIS asks, and the server answers with status 200 and a text.
    result["server_errors"] = {}
    for key, style, fmt in (("jpeg", "default", "image/jpeg"), ("style", "nosuchstyle", "image/png")):
        layer = wms_layer(key, "compass", style, fmt)
        entry = {"valid": layer.isValid()}
        if layer.isValid():
            mark = len(log)
            entry["draw_errors"] = draw([layer], QgsRectangle(3600000, 4800000, 3600256, 4800256), (256, 256), f"{out}/{key}.png")
            entry["provider_error"] = layer.dataProvider().lastError()
            entry["provider_error_title"] = layer.dataProvider().lastErrorTitle()
            entry["log"] = log[mark:]
        else:
            entry["layer_error"] = layer.error().message()
        result["server_errors"][key] = entry
else:
    # A picture to look at: the historic peninsula of Istanbul, three layers from the demo database.
    layers = [wms_layer(n, n) for n in ("roads", "buildings", "landuse")]  # the first is on top
    result["valid"] = [l.isValid() for l in layers]
    result["errors"] = [l.error().message() for l in layers]
    if all(result["valid"]):
        # 1100 x 800 pixels at 4.78 m a pixel (level 15), centred on the peninsula.
        cx, cy, res = 3223255.86, 5014111.82, 4.777314267823516
        w, h = 1100, 800
        result["draw_errors"] = draw(layers, QgsRectangle(cx - w * res / 2, cy - h * res / 2, cx + w * res / 2, cy + h * res / 2), (w, h), f"{out}/istanbul.png")

result["log"] = log[:20]
print("RESULT " + json.dumps(result))
app.exitQgis()
sys.stdout.flush()
os._exit(0)
