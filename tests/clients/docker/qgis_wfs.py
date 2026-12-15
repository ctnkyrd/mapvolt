"""QGIS through PyQGIS, without a screen, as a WFS 2.0.0 client of Mapvolt. Run by docker/qgis-wfs.mjs in the QGIS image.

Environment: POINTS, ODD and DOWN are the addresses of three servers (each without /wfs). Prints one line
"RESULT {json}". It decides nothing: the test in Node compares it with what PostgreSQL says.

1. points: 50,000 points are read in pages (QGIS asks for the page size that the Capabilities give). Then a categorized
   style with one category off. QGIS 3.44 does not send the filter of a style to the server by itself, so, as the
   recorded filters of the project do, the filter() of the renderer is set as the filter of the layer. QGIS writes it.
2. odd: a table with interval, bytea, numeric, name and a column called "1 bad name".
3. down: a server whose database cannot be reached.
"""
import json
import os
import sys

from qgis.core import (Qgis, QgsApplication, QgsCategorizedSymbolRenderer, QgsMapSettings, QgsRenderContext,
                       QgsRendererCategory, QgsSymbol, QgsVectorLayer)
from qgis.PyQt.QtCore import QEventLoop, QTimer

app = QgsApplication([], False)
app.initQgis()
log = []
app.messageLog().messageReceived.connect(lambda message, tag, level: log.append({"tag": tag, "level": int(level), "message": message}))


def pump(seconds):
    loop = QEventLoop()
    QTimer.singleShot(int(seconds * 1000), loop.quit)
    loop.exec()


def wfs_layer(base, typename, name):
    uri = (f"pagingEnabled='default' preferCoordinatesForWfsT11='false' srsname='EPSG:3857' typename='{typename}' "
           f"url='{base}/wfs' version='auto'")
    return QgsVectorLayer(uri, name, "WFS")


result = {"qgis": Qgis.version()}

# 1. points
layer = wfs_layer(os.environ["POINTS"], "mapvolt:points", "points")
result["points_valid"] = layer.isValid()
result["points_error"] = layer.error().summary()
if layer.isValid():
    result["points_fields"] = [[f.name(), f.typeName()] for f in layer.fields()]
    result["points_ids"] = [f["id"] for f in layer.getFeatures()]

    categories = [QgsRendererCategory(v, QgsSymbol.defaultSymbol(Qgis.GeometryType.Point), v, v != "c") for v in "abcde"]
    renderer = QgsCategorizedSymbolRenderer("category", categories)
    layer.setRenderer(renderer)
    settings = QgsMapSettings()
    settings.setLayers([layer])
    settings.setDestinationCrs(layer.crs())
    settings.setExtent(layer.extent())
    context = QgsRenderContext.fromMapSettings(settings)
    renderer.startRender(context, layer.fields())
    result["points_filter"] = renderer.filter(layer.fields())
    renderer.stopRender(context)
    result["points_subset_set"] = layer.setSubsetString(result["points_filter"])
    result["points_filtered_ids"] = [f["id"] for f in layer.getFeatures()]

# 2. odd columns
odd = wfs_layer(os.environ["ODD"], "mapvolt:odd", "odd")
result["odd_valid"] = odd.isValid()
result["odd_error"] = odd.error().summary()
if odd.isValid():
    result["odd_fields"] = [[f.name(), f.typeName()] for f in odd.fields()]
    names = [fld.name() for fld in odd.fields()]
    shown = lambda v: None if v is None or str(v) == "NULL" else str(v)
    result["odd_rows"] = [{n: shown(row[n]) for n in names} for row in odd.getFeatures()]

# 3. a database that cannot be reached
down = wfs_layer(os.environ["DOWN"], "mapvolt:points", "down")
result["down_valid"] = down.isValid()
result["down_error"] = down.error().summary()
pump(1)

result["log"] = log[:30]
print("RESULT " + json.dumps(result))
app.exitQgis()
sys.stdout.flush()
os._exit(0)
