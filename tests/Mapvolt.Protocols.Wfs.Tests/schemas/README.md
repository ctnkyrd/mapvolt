# Stored schemas of the WFS

Whole answers of DescribeFeatureType. The tests beside this folder compare our bytes with them.

The files were written by hand from the specification in `design/`, OGC 09-025r2 and OGC 07-036. **Never replace one by the output of a writer.** Each is valid together with `gml.xsd` 3.2.1, and so is each feature of the [stored pages](../pages/README.md) with the schema of its layer.

After the geometry element of a line or area layer stands one comment, `<!-- restricted to LineString -->` or `Polygon`, `MultiLineString`, `MultiPolygon`, in the form GDAL writes it. GDAL reads it and narrows the GML type: without it a line layer becomes `COMPOUNDCURVE`. Points and geometries of no certain kind have none.

`wfs:member` accepts an element without a declaration. So a validator must be given each feature by itself, not only the page.

| Schema | Shows | Pages with its layers |
|---|---|---|
| `parcels` | One layer | `parcels`, `without-geometry`, `last-page` |
| `values` | One column of each type | `values` |
| `names` | Columns that are no XML names | `names` |
| `geometries` | Single and multi points, lines and areas, then two columns of no certain kind | all others with features |
| `properties` | The columns that the document chooses, see `SchemaTests` | none |
| `empty` | No layer for WFS | none |
