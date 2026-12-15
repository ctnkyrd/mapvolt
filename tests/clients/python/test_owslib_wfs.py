"""OWSLib WebFeatureService 2.0.0 against a Mapvolt server with the document documents/wfs.yaml.

Run through scripts/run.mjs, or by hand with MAPVOLT_WFS_URL (the address of such a server, without /wfs) in the
environment, and the container mapvolt-testdb running (or MAPVOLT_TEST_DB_CONTAINER naming another):

    python -I -m unittest discover -s python -v

What the layers must hold comes from PostgreSQL, through `docker exec ... psql`, never from the server.
"""
import json
import os
import subprocess
import unittest

from lxml import etree
from owslib.util import ServiceException, openURL
from owslib.wfs import WebFeatureService

URL = os.environ.get("MAPVOLT_WFS_URL")
PAGE = 25  # smaller than the 30 of the server, so that the client decides the size
GML = "application/gml+xml; version=3.2"
GEOJSON = "application/geo+json"
WFS_NS = "{http://www.opengis.net/wfs/2.0}"
GML_NS = "{http://www.opengis.net/gml/3.2}"
# name, table, key column
LAYERS = [("stops", "transit.stops", "stop_code"), ("parcels", "cadastre.parcels", "id"), ("roads", "osm.roads", "id")]


def psql(sql):
    container = os.environ.get("MAPVOLT_TEST_DB_CONTAINER", "mapvolt-testdb")
    done = subprocess.run(
        ["docker", "exec", container, "psql", "--username", "postgres", "--dbname", "mapvolt_test", "--no-psqlrc",
         "--set", "ON_ERROR_STOP=1", "--tuples-only", "--no-align", "--field-separator", "|", "--command", sql],
        capture_output=True, text=True, check=True,
    )
    return [line.split("|") for line in done.stdout.splitlines() if line]


def keys_of(table, column, where="true"):
    return sorted(row[0] for row in psql(f"select {column} from {table} where {where}"))


def json_page(page, column):
    return [str(f["properties"][column]) for f in page["features"]], any(l["rel"] == "next" for l in page.get("links", []))


def gml_page(data, column):
    root = etree.fromstring(data)
    rows = []
    for member in root.findall(WFS_NS + "member"):
        feature = member[0]
        rows.append((feature.get(GML_NS + "id"), feature.find("{urn:mapvolt:features}" + column).text))
    return [text for _, text in rows], [i for i, _ in rows], root.get("next") is not None


@unittest.skipUnless(URL, "MAPVOLT_WFS_URL is not set: no server to ask")
class WebFeatureServiceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.wfs = WebFeatureService(URL + "/wfs", version="2.0.0")

    def pages(self, name, column, output, **options):
        """Every page of a layer in one format, as the keys in the order they came, and the number of pages."""
        keys, ids, start = [], [], 0
        for count in range(1, 1000):
            response = self.wfs.getfeature(typename=f"mapvolt:{name}", maxfeatures=PAGE, startindex=start, outputFormat=output, **options)
            if output == GEOJSON:
                rows, more = json_page(json.loads(response.read()), column)
                ids = None
            else:
                rows, found, more = gml_page(response.read(), column)
                ids += found
            keys += rows
            if not more:
                return keys, ids, count
            start += PAGE
        self.fail("the pages do not end")

    def test_contents(self):
        self.assertEqual(self.wfs.identification.title, "WFS client tests")
        self.assertEqual(self.wfs.identification.version, "2.0.0")
        self.assertEqual(sorted(self.wfs.contents), ["mapvolt:parcels", "mapvolt:roads", "mapvolt:stops"])
        stops = self.wfs.contents["mapvolt:stops"]
        self.assertEqual(stops.title, "Stops")
        # The first system is the one of the layer, then degrees.
        self.assertEqual([str(c) for c in stops.crsOptions[:2]], ["urn:ogc:def:crs:EPSG::3857", "urn:ogc:def:crs:EPSG::4326"])
        # The box in the Capabilities is an estimate: it holds the real extent, give or take a hundredth of a degree,
        # and it is longitude first. Swapped axes would be far away.
        (xmin, ymin, xmax, ymax), = [[float(v) for v in row] for row in psql(
            "select ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) from (select ST_Extent(ST_Transform(geom, 4326)) e from transit.stops) t")]
        for got, want in zip(stops.boundingBoxWGS84, (xmin, ymin, xmax, ymax)):
            self.assertAlmostEqual(got, want, delta=0.01)

    def test_get_schema_gives_the_columns_and_the_geometry(self):
        schema = self.wfs.get_schema("mapvolt:stops")
        self.assertEqual(schema["properties"], {"stop_code": "string", "name": "string", "opened_at": "dateTime"})
        self.assertEqual((schema["geometry"], schema["geometry_column"]), ("Point", "geom"))
        parcels = self.wfs.get_schema("mapvolt:parcels")
        self.assertEqual({k: v for k, v in parcels["properties"].items() if k != "geom"}, {"id": "int", "status": "string"})
        # A polygon layer says gml:SurfacePropertyType, which OWSLib 0.36.0 calls "3D Polygon" whatever the dimension is.
        self.assertIn(parcels["geometry"], ("Polygon", "3D Polygon"))
        # OWSLib 0.36.0 does not know gml:CurvePropertyType, which is what a line layer says, so it shows no geometry.
        roads = self.wfs.get_schema("mapvolt:roads")
        self.assertEqual({k: v for k, v in roads["properties"].items() if k != "geom"}, {"id": "int", "class": "string", "tunnel": "boolean"})
        self.assertIn("geom", roads["properties"])

    def test_every_key_arrives_once_in_both_formats(self):
        for name, table, column in LAYERS:
            expected = keys_of(table, column)
            for output in (GEOJSON, GML):
                with self.subTest(layer=name, format=output):
                    rows, ids, pages = self.pages(name, column, output)
                    self.assertEqual(pages, -(-len(expected) // PAGE), "pages")
                    self.assertEqual(sorted(rows), expected)  # a repeated or a missing key shows here
                    if ids is not None:
                        self.assertEqual(sorted(ids), sorted(f"{name}.{key}" for key in expected))

    def test_bbox_of_owslib_gives_the_rows_of_postgis(self):
        box = (3600200.5, 4800300.5, 3600700.5, 4800800.5)  # the system of the layer: the first of crsOptions
        expected = keys_of("transit.stops", "stop_code", f"geom && ST_MakeEnvelope({', '.join(map(str, box))}, 3857)")
        self.assertTrue(0 < len(expected) < 80)
        rows, _, _ = self.pages("stops", "stop_code", GEOJSON, bbox=box)
        self.assertEqual(sorted(rows), expected)

    def test_a_bad_filter_gives_our_text(self):
        # OWSLib 0.36.0 sends `filter=` over GET as QUERY, which WFS 2.0.0 does not have. We say so and name the cure.
        with self.assertRaises(ServiceException) as caught:
            self.wfs.getfeature(typename="mapvolt:stops", filter="<Filter><not well formed", outputFormat=GEOJSON)
        text = str(caught.exception)
        self.assertIn("OptionNotSupported", text)
        self.assertIn("QUERY is not supported. Send the filter as FILTER", text)

    def test_a_bad_filter_in_the_right_parameter_gives_our_text(self):
        url = f"{URL}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:stops&FILTER=%3Cnot+well+formed"
        with self.assertRaises(ServiceException) as caught:
            openURL(url)
        self.assertIn("OperationParsingFailed", str(caught.exception))
        self.assertIn("FILTER is not well-formed XML", str(caught.exception))

    def test_an_unknown_layer_gives_our_text(self):
        with self.assertRaises(ServiceException) as caught:
            self.wfs.getfeature(typename="mapvolt:nosuchlayer", outputFormat=GEOJSON)
        self.assertIn("nosuchlayer", str(caught.exception))


if __name__ == "__main__":
    unittest.main()
