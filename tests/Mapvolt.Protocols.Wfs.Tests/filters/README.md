# Recorded filters

The value of `FILTER` as real programs sent it to a small test server that answered like Mapvolt. Each file is the value after percent decoding, nothing else: no newline added, no pretty printing. `RecordedFilterTests` gives each one the expected tree or error.

The data was made up for the recording: layer `parcels` (EPSG:3857, columns `id`, `ad`, `kind`, `floors`, `area`, `price`, `code`, `built`, `updated`, `İlçe Sınırı`, `geom`) and layer `places` (EPSG:4326, `id`, `name`, `pop`, `geom`). The files were made for Mapvolt and are under the licence of this repository. They hold no path, user or host name.

QGIS 3.44.16 sends only the filter of a layer. A file named `replay` is the filter of a style, given to QGIS as the filter of the layer: this is what QGIS 4 sends for a style.

| File | Program | What the user did |
|---|---|---|
| `qgis-subset-eq-text.xml` | QGIS 3.44.16 | layer filter kind = 'konut' (no box) |
| `qgis-replay-cat-one-off-box.xml` | QGIS 3.44.16 | REPLAY of 'categorized style, 'ticari' switched off; view extent option on': filter() of the style sent as layer filter, as QGIS 4.x sends a style filter |
| `qgis-replay-cat-default-on.xml` | QGIS 3.44.16 | REPLAY of 'categorized style, 'ticari' off and the default category ('all other values') on; option off': filter() of the style sent as layer filter, as QGIS 4.x sends a style filter |
| `qgis-subset-in-null-box.xml` | QGIS 3.44.16 | layer filter NOT IN together with IS NULL, with the view extent as a box |
| `qgis-replay-rules-two-nobox.xml` | QGIS 3.44.16 | REPLAY of 'same rule-based style, option off': filter() of the style sent as layer filter, as QGIS 4.x sends a style filter |
| `qgis-subset-ilike.xml` | QGIS 3.44.16 | layer filter ad ILIKE 'ç%' (no box) |
| `qgis-subset-like-escaped.xml` | QGIS 3.44.16 | layer filter LIKE with the escaped % and _ of the data (no box) |
| `qgis-subset-date-box.xml` | QGIS 3.44.16 | layer filter date >= '2020-01-01', with the view extent as a box |
| `qgis-subset-datetime-space.xml` | QGIS 3.44.16 | layer filter date and time with a space (no box) |
| `qgis-subset-odd-name.xml` | QGIS 3.44.16 | layer filter on the column İlçe Sınırı (name as the schema has it) (no box) |
| `qgis-subset-places-box.xml` | QGIS 3.44.16 | layer filter name = 'Taksim' on the EPSG:4326 layer, with the view extent as a box (axis order in the filter) |
| `qgis-subset-eq-quote.xml` | QGIS 3.44.16 | layer filter with a quote, double quotes, & and < in the value (no box) |
| `qgis-subset-text-number-unquoted.xml` | QGIS 3.44.16 | layer filter on a text column, = 101 (no quotes) (no box) |
| `qgis-subset-fn-upper-like.xml` | QGIS 3.44.16 | layer filter with upper() and LIKE (no box) |
| `qgis-replay-cat-expression.xml` | QGIS 3.44.16 | REPLAY of 'categorized style on an expression: upper(kind)': filter() of the style sent as layer filter, as QGIS 4.x sends a style filter |
| `qgis-subset-arith.xml` | QGIS 3.44.16 | layer filter with arithmetic (no box) |
| `qgis-subset-spatial-intersects.xml` | QGIS 3.44.16 | layer filter intersects() with a polygon (no box) |
| `qgis-subset-true.xml` | QGIS 3.44.16 | layer filter 1 = 1 (no box) |
| `gdal313-where-eq-text.xml` | GDAL ogr2ogr 3.13.3 | -where kind = 'konut' |
| `gdal313-where-in-8.xml` | GDAL ogr2ogr 3.13.3 | -where floors IN (0,1,2,3,4,5,6,7) (eight values, shape of the Or tree) |
| `gdal313-where-not-in.xml` | GDAL ogr2ogr 3.13.3 | -where kind NOT IN ('konut','ticari') |
| `gdal313-where-like-star.xml` | GDAL ogr2ogr 3.13.3 | -where ad LIKE '*ı*' and ad LIKE 'I_ık%' |
| `gdal313-where-and-or.xml` | GDAL ogr2ogr 3.13.3 | -where (kind = 'konut' OR floors > 4) AND NOT area < 100 |
| `gdal313-where-is-not-null.xml` | GDAL ogr2ogr 3.13.3 | -where kind IS NOT NULL |
| `gdal313-where-odd-name.xml` | GDAL ogr2ogr 3.13.3 | -where on the column İlçe Sınırı (name as GDAL sees it) |
| `gdal313-where-eq-quote.xml` | GDAL ogr2ogr 3.13.3 | -where with a quote and ampersand in the value |
| `gdal313-where-date.xml` | GDAL ogr2ogr 3.13.3 | -where built >= '2020-01-01' (date column) |
| `gdal313-where-datetime-z.xml` | GDAL ogr2ogr 3.13.3 | -where updated <= '2026-12-14T10:00:00Z' (with zone) |
| `gdal313-sql-join.xml` | GDAL ogr2ogr 3.13.3 | -sql with JOIN of two layers |
| `gdal313-where-spat.xml` | GDAL ogr2ogr 3.13.3 | -where kind = 'konut' together with -spat |
| `gdal313-spat-places.xml` | GDAL ogr2ogr 3.13.3 | -spat on the EPSG:4326 layer (axis order) |
| `gdal313-spat-places-t-srs-4326.xml` | GDAL ogr2ogr 3.13.3 | -spat on the EPSG:4326 layer together with -t_srs EPSG:4326 |
| `gdal313-spat-t-srs.xml` | GDAL ogr2ogr 3.13.3 | -spat together with -t_srs EPSG:4326 (SRSNAME and a box in one request) |
| `gdal313-spat-places-t-srs.xml` | GDAL ogr2ogr 3.13.3 | -spat on the EPSG:4326 layer together with -t_srs EPSG:3857 |
| `owslib-filter-between.xml` | OWSLib 0.36.0 | filter PropertyIsBetween |
| `owslib-filter-eq-turkish.xml` | OWSLib 0.36.0 | filter PropertyIsEqualTo with Turkish letters |
| `owslib-filter-like-ci.xml` | OWSLib 0.36.0 | filter PropertyIsLike matchCase=False |
| `owslib-filter-bbox.xml` | OWSLib 0.36.0 | filter with fes2.BBox |
| `qgis-replay-cat-1000-one-off.xml` | QGIS 3.44.16 | REPLAY of 'categorized style with 1000 categories (mah0000...), one off; option on': filter() of the style sent as layer filter, as QGIS 4.x sends a style filter |

`gdal313-where-in-250.query` is no filter but a whole query: the GetFeature of ogr2ogr 3.13.3 with `-where ad IN (250 values)`, as it was sent, without the question mark. It is longer than the limit of 32 KB.
