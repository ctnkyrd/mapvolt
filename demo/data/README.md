# Demo data

`istanbul.sql.gz` holds a part of Istanbul: the historic peninsula, Galata, and the shore of Üsküdar (28.945 to 29.020
east, 41.000 to 41.040 north). It is plain SQL with the geometries as text.

| Table | Content |
|---|---|
| `osm.sea` | The sea, cut from the area along the coastline |
| `osm.green` | Parks, woods, cemeteries |
| `osm.buildings` | Buildings. `class` is `worship`, `landmark` or `other`. Only the first two keep their name |
| `osm.roads`, `osm.rails` | Lines with a `class` and a `tunnel` column |
| `osm.stops` | Ferry terminals, stations and tram stops |

## Source and licence

© OpenStreetMap contributors. The data is available under the
[Open Database License 1.0](https://opendatacommons.org/licenses/odbl/1-0/), see
[openstreetmap.org/copyright](https://www.openstreetmap.org/copyright). This licence covers the data file only.
`extract.sql`, `reader.sql` and the program are under the Apache License 2.0. OpenStreetMap is a trade mark of the
OpenStreetMap Foundation, which does not endorse this project.

The source is the extract of Turkey by Geofabrik (https://download.geofabrik.de/europe/turkey.html), downloaded on
12 December 2026. Changes: only the area above, fewer columns, EPSG:3857, coordinates rounded to 0.1 m, and the sea
made from the coastline.

## Make it again

```
ogr2ogr -f PostgreSQL "PG:dbname=work" turkey-latest.osm.pbf -spat 28.935 40.995 29.03 41.05 \
  -lco GEOMETRY_NAME=geom points lines multipolygons
psql -d work -f extract.sql
```

Then write the tables of the schema `osm` with `COPY`. A newer extract gives other numbers of features.
