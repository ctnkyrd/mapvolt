# Stored pages of the WFS

Whole answers of GetFeature: `.gml` is GML 3.2, `.geojson` is GeoJSON. Two kinds of tests read them. The tests beside this folder compare the bytes of our writers with them. The client tests give them to programs that are not ours.

The files were written by hand from the specification in `design/`, OGC 09-025r2, OGC 07-036 and RFC 7946. **Never replace one by the output of a writer.** The GML files are valid against `wfs.xsd` 2.0 and `gml.xsd` 3.2 with the types in `types.xsd`. The data is invented.

In GeoJSON a writer may escape characters of a string in another way, for example `\u003C` for `<`. Everything else is compared byte for byte.

| Page | Shows |
|---|---|
| `parcels` | A page with a next one: the total is not known. A feature without geometry and with a `NULL`. Projected from EPSG:3857 |
| `without-geometry` | The same rows when the client did not ask for the geometry |
| `last-page` | The same rows after 20,000 others: the total is known, and there is no next page. GML has the address of the page before, GeoJSON does not |
| `empty` | A table without rows: 0 match |
| `beyond-the-end` | A start after the last row, or `COUNT=0` on a full table: the total is not known |
| `hits` | `RESULTTYPE=hits`: the number, no features, and the address of the first page |
| `single-geometries` | A column that allows only single geometries: point, line, polygon with a hole; then rows with two parts; then nothing |
| `multi-geometries` | A column that allows more: one part is a multi geometry too. Two collections of several kinds. Latitude first in GML |
| `crs-4326-urn`, `-http` | The two forms of a name with the order of EPSG: latitude first in GML |
| `crs-4326-short`, `-old` | The same point with the two forms that are always east first (GML only) |
| `crs-84-urn`, `-http`, `-short`, `-ogc` | The four names of longitude and latitude. Only `-urn` exists as GeoJSON |
| `crs-5254-urn`, `-short` | A projected system with the north first, and the form that turns it. `crs` in GeoJSON |
| `numbers-stored` | Coordinates in the CRS of the table: the shortest text that reads back the same |
| `numbers-degrees`, `numbers-metres` | Projected coordinates: 9 decimals in degrees, 4 in metres, no zeros at the end, never `-0`, never an exponent |
| `values` | One column of each type; a row of `NULL`; `NaN` and both infinities, as `numeric` and as `double precision` |
| `names` | Columns that are no XML names, and a key of two parts with a dot, a minus and an empty text |

The point of every `crs-4326` and `crs-84` page is longitude 32.123456789012, latitude 39.5.
