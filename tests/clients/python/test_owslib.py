"""OWSLib against a configured and an empty Mapvolt server.

Run through scripts/run.mjs, or by hand with MAPVOLT_URL (a server with the document documents/clients.yaml)
and MAPVOLT_EMPTY_URL (a server without a document) in the environment:

    python -I -m unittest discover -s python -v
"""
import os
import struct
import unittest
import zlib

from owslib.util import ServiceException
from owslib.wms import WebMapService

CONFIGURED = os.environ.get("MAPVOLT_URL")
EMPTY = os.environ.get("MAPVOLT_EMPTY_URL")


def read_png(data):
    """Width, height and RGBA rows of an 8 bit PNG without interlacing (what Mapvolt writes)."""
    assert data[:8] == b"\x89PNG\r\n\x1a\n", "not a PNG file"
    pos, parts, header = 8, [], None
    while pos < len(data):
        length, kind = struct.unpack(">I4s", data[pos : pos + 8])
        body = data[pos + 8 : pos + 8 + length]
        if kind == b"IHDR":
            header = struct.unpack(">IIBBBBB", body)
        elif kind == b"IDAT":
            parts.append(body)
        pos += 12 + length
    width, height, depth, colour, _, _, interlace = header
    assert depth == 8 and interlace == 0 and colour in (2, 6), f"unsupported PNG {header}"
    channels = 3 if colour == 2 else 4
    raw = zlib.decompress(b"".join(parts))
    stride = width * channels
    rows, previous = [], bytearray(stride)
    for y in range(height):
        kind = raw[y * (stride + 1)]
        line = bytearray(raw[y * (stride + 1) + 1 : (y + 1) * (stride + 1)])
        for x in range(stride):
            left = line[x - channels] if x >= channels else 0
            up = previous[x]
            up_left = previous[x - channels] if x >= channels else 0
            if kind == 1:
                line[x] = (line[x] + left) & 255
            elif kind == 2:
                line[x] = (line[x] + up) & 255
            elif kind == 3:
                line[x] = (line[x] + ((left + up) >> 1)) & 255
            elif kind == 4:
                p = left + up - up_left
                pa, pb, pc = abs(p - left), abs(p - up), abs(p - up_left)
                line[x] = (line[x] + (left if pa <= pb and pa <= pc else up if pb <= pc else up_left)) & 255
        rows.append(line)
        previous = line
    return width, height, channels, rows


def colour_at(picture, x, y):
    _, _, channels, rows = picture
    r, g, b = rows[y][x * channels : x * channels + 3]
    return f"#{r:02x}{g:02x}{b:02x}"


@unittest.skipUnless(CONFIGURED, "MAPVOLT_URL is not set: no configured server to ask")
class ConfiguredServer(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.wms = WebMapService(CONFIGURED + "/wms", version="1.3.0")

    def test_capabilities_are_read(self):
        self.assertEqual(self.wms.identification.version, "1.3.0")
        self.assertEqual(self.wms.identification.title, "Client tests")
        self.assertEqual(sorted(self.wms.contents), ["compass", "parcels", "roads", "stops"])

    def test_layers_have_styles_crs_and_boxes(self):
        for name, layer in self.wms.contents.items():
            with self.subTest(layer=name):
                self.assertTrue(layer.title)
                self.assertIn("default", layer.styles)
                self.assertCountEqual(layer.crsOptions, ["EPSG:3857", "EPSG:4326", "CRS:84"])  # OWSLib keeps no order
                west, south, east, north = layer.boundingBoxWGS84
                self.assertTrue(-180 < west < east < 180 and -90 < south < north < 90)
                minx, miny, maxx, maxy, crs = layer.boundingBox
                self.assertEqual(crs, "EPSG:3857")
                self.assertTrue(minx < maxx and miny < maxy)
        self.assertEqual(list(self.wms.contents["compass"].styles), ["default", "night"])

    def test_operations_and_formats(self):
        get_map = self.wms.getOperationByName("GetMap")
        self.assertEqual(get_map.formatOptions, ["image/png"])
        self.assertTrue(get_map.methods[0]["url"].startswith(CONFIGURED))

    def test_map_by_the_values_found_in_the_capabilities(self):
        # Layer, style, CRS and box all come from the Capabilities, nothing is typed in.
        layer = self.wms.contents["compass"]
        style = [name for name in layer.styles if name == "night"][0]
        minx, miny, maxx, maxy, crs = layer.boundingBox
        width, height = 400, 468
        reply = self.wms.getmap(
            layers=["compass"], styles=[style], srs=crs, bbox=(minx, miny, maxx, maxy), size=(width, height),
            format=self.wms.getOperationByName("GetMap").formatOptions[0], transparent=True,
        )
        picture = read_png(reply.read())
        self.assertEqual(picture[:2], (width, height))

        # By hand, from the coordinates of tests/database/seed.sql: north-west square 3600040..3600080 x 4800200..4800240,
        # south-east rectangle 3600160..3600220 x 4800030..4800060. The fill of the style "night" is #1040c0.
        def pixel(x, y):
            return int((x - minx) / (maxx - minx) * width), int((maxy - y) / (maxy - miny) * height)

        for name, (x, y) in {"north-west square": (3600060, 4800220), "south-east rectangle": (3600190, 4800045)}.items():
            px, py = pixel(x, y)
            self.assertEqual(colour_at(picture, px, py), "#1040c0", name)
        # North is up: the square lies above and to the left of the rectangle.
        self.assertLess(pixel(3600060, 4800220)[1], pixel(3600190, 4800045)[1])
        self.assertLess(pixel(3600060, 4800220)[0], pixel(3600190, 4800045)[0])
        # Transparent: a pixel of the margin has alpha 0.
        _, _, channels, rows = picture
        self.assertEqual(channels, 4)
        self.assertEqual(rows[2][2 * channels + 3], 0)

    def test_default_style_is_red(self):
        reply = self.wms.getmap(layers=["compass"], styles=[""], srs="EPSG:3857", bbox=(3600000, 4800000, 3600256, 4800256),
                                size=(256, 256), format="image/png")
        picture = read_png(reply.read())
        self.assertEqual(colour_at(picture, 60, 36), "#d02010")  # the north-west square: columns 40..79, rows 16..55
        self.assertEqual(colour_at(picture, 190, 211), "#d02010")  # the south-east rectangle: columns 160..219, rows 196..225
        self.assertEqual(colour_at(picture, 120, 120), "#ffffff")

    def test_maps_in_degrees_show_the_same_place(self):
        # 3600000,4800000,3600256,4800256 by ST_Transform of PostGIS 3.7.0. OWSLib is given the box east first and puts
        # north first by itself where version 1.3.0 wants that.
        box = (32.33935022830277, 39.5447121794509, 32.34164991543012, 39.54648550985632)
        old = WebMapService(CONFIGURED + "/wms", version="1.1.1")
        for wms, crs in ((self.wms, "EPSG:4326"), (self.wms, "CRS:84"), (old, "EPSG:4326")):
            with self.subTest(version=wms.identification.version, crs=crs):
                picture = read_png(wms.getmap(layers=["compass"], styles=[""], srs=crs, bbox=box, size=(256, 256),
                                              format="image/png").read())
                self.assertEqual(colour_at(picture, 60, 36), "#d02010")
                self.assertEqual(colour_at(picture, 190, 211), "#d02010")
                self.assertEqual(colour_at(picture, 120, 120), "#ffffff")
                self.assertEqual(colour_at(picture, 60, 219), "#ffffff")  # red if the map were upside down

    def test_error_text_is_readable(self):
        with self.assertRaises(ServiceException) as caught:
            self.wms.getmap(layers=["nosuch"], styles=[""], srs="EPSG:3857", bbox=(3600000, 4800000, 3600256, 4800256),
                            size=(256, 256), format="image/png")
        self.assertIn("LAYERS contains 'nosuch', which is not a layer of this service", str(caught.exception))
        self.assertIn("Use the names listed by GetCapabilities", str(caught.exception))

    def test_other_format_names_the_cure(self):
        with self.assertRaises(ServiceException) as caught:
            self.wms.getmap(layers=["compass"], styles=[""], srs="EPSG:3857", bbox=(3600000, 4800000, 3600256, 4800256),
                            size=(256, 256), format="image/jpeg")
        self.assertIn("Use FORMAT=image/png", str(caught.exception))

    # Without a version OWSLib asks for 1.1.1, and it cannot read another version in the answer then. The default is
    # what most callers use, so the list, the boxes and a map are checked again for that document.
    def test_capabilities_asked_as_1_1_1_are_read(self):
        for settings in ({}, {"version": "1.1.1"}):
            with self.subTest(settings=settings):
                wms = WebMapService(CONFIGURED + "/wms", **settings)
                self.assertEqual(wms.identification.version, "1.1.1")
                self.assertEqual(wms.identification.title, "Client tests")
                self.assertEqual(sorted(wms.contents), ["compass", "parcels", "roads", "stops"])
                self.assertEqual(wms.getOperationByName("GetMap").formatOptions, ["image/png"])
                for name, layer in wms.contents.items():
                    other = self.wms.contents[name]
                    self.assertEqual(layer.title, other.title)
                    self.assertEqual(list(layer.styles), list(other.styles))
                    self.assertCountEqual(layer.crsOptions, ["EPSG:3857", "EPSG:4326"])  # CRS:84 came with 1.3.0
                    self.assertEqual(layer.boundingBox, other.boundingBox)
                    self.assertEqual(layer.boundingBoxWGS84, other.boundingBoxWGS84)

    def test_map_in_1_1_1_by_the_values_found_in_the_capabilities(self):
        pictures = []
        for wms in (WebMapService(CONFIGURED + "/wms"), self.wms):
            minx, miny, maxx, maxy, srs = wms.contents["compass"].boundingBox
            reply = wms.getmap(layers=["compass"], styles=["night"], srs=srs, bbox=(minx, miny, maxx, maxy),
                               size=(400, 468), format="image/png", transparent=True)
            pictures.append(read_png(reply.read()))
        old, current = pictures
        self.assertEqual(old, current)
        # Not an empty picture: the fill of the style "night" is in it.
        self.assertIn("#1040c0", {colour_at(old, x, y) for x in range(0, 400, 8) for y in range(0, 468, 8)})


@unittest.skipUnless(EMPTY, "MAPVOLT_EMPTY_URL is not set: no empty server to ask")
class EmptyServer(unittest.TestCase):
    def test_capabilities_without_layers_are_read(self):
        wms = WebMapService(EMPTY + "/wms", version="1.3.0")
        self.assertEqual(wms.identification.version, "1.3.0")
        self.assertEqual(wms.identification.title, "Mapvolt")
        self.assertEqual(list(wms.contents), [])
        self.assertEqual(wms.getOperationByName("GetMap").formatOptions, ["image/png"])

    def test_a_map_asks_for_a_layer_that_does_not_exist(self):
        wms = WebMapService(EMPTY + "/wms", version="1.3.0")
        with self.assertRaises(ServiceException) as caught:
            wms.getmap(layers=["compass"], styles=[""], srs="EPSG:3857", bbox=(0, 0, 100, 100), size=(10, 10), format="image/png")
        self.assertIn("compass", str(caught.exception))


if __name__ == "__main__":
    unittest.main()
