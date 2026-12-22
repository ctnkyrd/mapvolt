namespace Mapvolt.Config.Tests;

/// <summary>
/// Every key of the document, wrong once. The base document is valid and has each key on a line of its own; a row
/// replaces one line. Line and column are checked exactly: the line is where the new text stands, the column is
/// written out by hand (indent + key + colon + space + 1 for a value).
/// </summary>
public sealed class ErrorTableTests
{
    private const string Base = """
        version: 1
        server:
          title: City maps
          public_url: https://maps.example.org/gis
          trusted_proxies: [10.0.0.0/8]
          cors: ["https://app.example.org"]
          crs: ["EPSG:5254"]
        wfs:
          namespace: https://maps.example.org/gis/features
        limits:
          deadline: 10s
          live_rows: 2000000
          waiting_bytes: 128MB
          page_features: 10000
          picture_side: 4096
        sources:
          city:
            type: postgis
            connection: env:CITY_DB
            transfer: twkb
            random_page_cost: 1.1
        layers:
          parcels:
            title: Parcels
            abstract: Land parcels
            source: city
            table: cadastre.parcels
            geometry: geom
            srid: 5254
            key: id
            filter: { tunnel: false }
            extent: [0, 0, 10, 10]
            services: [wms, wfs]
            properties: [id, name]
            refresh: 6h
            overview: auto
            styles:
              default:
                opacity: 0.8
                rules:
                  - when:
                      status: disputed
                    scale:
                      from: 1000
                      to: 50000
                    fill: "#d05040"
                    stroke:
                      color: "#602010"
                      width: 1.5
                      dash: [4, 3]
                      casing:
                        color: "#808080"
                        width: 1.25
                  - symbol:
                      shape: circle
                      size: 8
                      fill: "#2060c0"
                      stroke:
                        color: "#fffffe"
                        width: 0.5
        """;

    [Fact]
    public void The_base_document_is_valid()
    {
        var result = ConfigurationDocument.Parse(Base);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
    }

    // find: a text that is unique in the base; the line that holds it is replaced by newLine.
    public static TheoryData<string, string, int, string, string> Rows =>
        new()
        {
            // top level
            { "version: 1", "version: abc", 10, "version", "not a version number" },
            { "version: 1", "version: 0", 10, "version", "version: 0 is not a version this server reads" },
            { "wfs:", "wsf:", 1, "wsf", "Did you mean \"wfs\"" },
            // server
            { "title: City maps", "  title: [a]", 10, "server.title", "not text" },
            { "title: City maps", "  title: \"\"", 10, "server.title", "is empty" },
            { "title: City maps", "  titel: City maps", 3, "server.titel", "Did you mean \"title\"" },
            { "public_url:", "  public_url: ftp://x", 15, "server.public_url", "not a public address" },
            { "public_url:", "  public_url: https://user:pw@x.org", 15, "server.public_url", "not shown" },
            {
                "trusted_proxies:",
                "  trusted_proxies: [nope]",
                21,
                "server.trusted_proxies[0]",
                "not an address range"
            },
            { "trusted_proxies:", "  trusted_proxies: 5", 20, "server.trusted_proxies", "not a list" },
            { "cors:", "  cors: [\"x\"]", 10, "server.cors[0]", "not an origin" },
            { "cors:", "  cors: [\"*\", \"https://a.org\"]", 9, "server.cors", "allows every origin" },
            { "crs:", "  crs: [\"EPSG\"]", 9, "server.crs[0]", "not a coordinate system" },
            // wfs, limits
            { "namespace:", "  namespace: a b", 14, "wfs.namespace", "cannot be a namespace" },
            { "namespace:", "  namespce: https://a.org", 3, "wfs.namespce", "Did you mean \"namespace\"" },
            { "deadline:", "  deadline: soon", 13, "limits.deadline", "not a usable duration" },
            { "deadline:", "  deadline: 10", 13, "limits.deadline", "not a usable duration" },
            { "deadline:", "  deadline: 1ms", 13, "limits.deadline", "from 100ms to 10m" },
            { "live_rows:", "  live_rows: 0", 14, "limits.live_rows", "from 1 to 100,000,000" },
            { "waiting_bytes:", "  waiting_bytes: lots", 18, "limits.waiting_bytes", "not a usable size" },
            { "page_features:", "  page_features: 1.5", 18, "limits.page_features", "not a number of features" },
            { "picture_side:", "  picture_side: 8", 17, "limits.picture_side", "from 16 to 4,096" },
            { "picture_side:", "  picture_sid: 8", 3, "limits.picture_sid", "Did you mean \"picture_side\"" },
            // sources
            { "type: postgis", "    type: mysql", 11, "sources.city.type", "Allowed: postgis" },
            {
                "connection:",
                "    connection: \"Host=db;Password=hunter2\"",
                17,
                "sources.city.connection",
                "not shown"
            },
            { "connection:", "    connection: env:A B", 17, "sources.city.connection", "not shown" },
            { "connection:", "    connection: file:relative", 17, "sources.city.connection", "not shown" },
            { "connection:", "    password: hunter2", 5, "sources.city.password", "never belong in the document" },
            { "transfer:", "    transfer: tw", 15, "sources.city.transfer", "Did you mean \"twkb\"" },
            { "random_page_cost:", "    random_page_cost: -1", 23, "sources.city.random_page_cost", "above 0" },
            { "  city:", "  3city:", 3, "sources.3city", "not a valid source name" },
            // layers
            { "  parcels:", "  1parcels:", 3, "layers.1parcels", "[A-Za-z_][A-Za-z0-9_-]*" },
            { "title: Parcels", "    title: [a]", 12, "layers.parcels.title", "not text" },
            { "abstract:", "    abstract: [a]", 15, "layers.parcels.abstract", "not text" },
            { "source: city", "    source: citty", 13, "layers.parcels.source", "Did you mean \"city\"" },
            { "source: city", "    source: [city]", 13, "layers.parcels.source", "not text" },
            { "table:", "    table: a.b.c", 12, "layers.parcels.table", "A name with a dot is not supported" },
            { "table:", "    table: a.b.c", 12, "layers.parcels.table", "WITH (security_invoker = true)" },
            { "table:", "    table: a.b.c", 12, "layers.parcels.table", "columns that may be public" },
            { "table:", "    table: a.b.c", 12, "layers.parcels.table", "SELECT on the view" },
            { "table:", "    table: a.b.c", 12, "layers.parcels.table", "PostgreSQL 14 and older do not know it" },
            { "table:", "    table: \".x\"", 12, "layers.parcels.table", "both parts need at least one character" },
            { "table:", "    table: \"x.\"", 12, "layers.parcels.table", "both parts need at least one character" },
            { "table:", "    table: \"" + new string('ç', 32) + "\"", 12, "layers.parcels.table", "at most 63 bytes" },
            { "table:", "    table: \"a\\u0001b\"", 12, "layers.parcels.table", "control character" },
            { "geometry:", "    geometry: [a]", 15, "layers.parcels.geometry", "not text" },
            { "srid:", "    srid: x", 11, "layers.parcels.srid", "not an EPSG code" },
            { "srid:", "    srid: 0", 11, "layers.parcels.srid", "from 1 to 999,999" },
            { "key: id", "    key: [a, a]", 14, "layers.parcels.key[1]", "appears twice" },
            { "key: id", "    key: []", 10, "layers.parcels.key", "1 to 1,000 entries" },
            { "filter:", "    filter: 5", 13, "layers.parcels.filter", "not a condition" },
            { "filter:", "    filter: { tunnel: [] }", 23, "layers.parcels.filter.tunnel", "0 values" },
            { "extent:", "    extent: [0, 0, 10]", 13, "layers.parcels.extent", "needs 4 entries" },
            { "extent:", "    extent: [0]", 13, "layers.parcels.extent", "the list has 1 entry. It needs 4 entries" },
            { "extent:", "    extent: [0, 0, x, 10]", 20, "layers.parcels.extent[2]", "not a usable number" },
            { "extent:", "    extent: [5, 0, 1, 10]", 13, "layers.parcels.extent", "no area" },
            { "services:", "    services: [wms, x]", 21, "layers.parcels.services[1]", "Allowed: wms, wfs" },
            { "services:", "    services: [wms, wms]", 21, "layers.parcels.services[1]", "appears twice" },
            { "properties:", "    properties: [id, [x]]", 22, "layers.parcels.properties[1]", "not text" },
            { "refresh:", "    refresh: soon", 14, "layers.parcels.refresh", "from 1m to 366d" },
            { "overview:", "    overview: maybe", 15, "layers.parcels.overview", "Allowed: auto, off" },
            { "overview:", "    overview: { finest: x }", 25, "layers.parcels.overview.finest", "not a map level" },
            {
                "overview:",
                "    overview: { finst: 1 }",
                17,
                "layers.parcels.overview.finst",
                "Did you mean \"finest\""
            },
            { "title: Parcels", "    titel: Parcels", 5, "layers.parcels.titel", "Did you mean \"title\"" },
            // styles
            { "default:", "      3d:", 7, "layers.parcels.styles.3d", "not a valid style name" },
            { "opacity:", "        opacity: 2", 18, "layers.parcels.styles.default.opacity", "up to 1" },
            {
                "opacity:",
                "        opacty: 0.8",
                9,
                "layers.parcels.styles.default.opacty",
                "Did you mean \"opacity\""
            },
            // rules
            {
                "status:",
                "              status: [a, {b: 1}]",
                27,
                "layers.parcels.styles.default.rules[0].when.status",
                "not a value of a list"
            },
            {
                "status:",
                "              status: { foo: 1 }",
                25,
                "layers.parcels.styles.default.rules[0].when.status.foo",
                "unknown key"
            },
            {
                "status:",
                "              status: { gt: null }",
                29,
                "layers.parcels.styles.default.rules[0].when.status.gt",
                "NULL"
            },
            {
                "scale:",
                "            scal:",
                13,
                "layers.parcels.styles.default.rules[0].scal",
                "Did you mean \"scale\""
            },
            {
                "from:",
                "              from: x",
                21,
                "layers.parcels.styles.default.rules[0].scale.from",
                "scale denominator"
            },
            { "to: 50000", "              to: 0", 19, "layers.parcels.styles.default.rules[0].scale.to", "above 0" },
            {
                "from: 1000",
                "              from: 60000",
                21,
                "layers.parcels.styles.default.rules[0].scale",
                "not below to"
            },
            {
                "fill: \"#d05040\"",
                "            fill: red",
                19,
                "layers.parcels.styles.default.rules[0].fill",
                "not a colour"
            },
            {
                "fill: \"#d05040\"",
                "            fill: #d05040",
                18,
                "layers.parcels.styles.default.rules[0].fill",
                "write the colour in quotes"
            },
            {
                "fill: \"#d05040\"",
                "            fill: \"#d0504\"",
                19,
                "layers.parcels.styles.default.rules[0].fill",
                "not a colour"
            },
            {
                "color: \"#602010\"",
                "              color: red",
                22,
                "layers.parcels.styles.default.rules[0].stroke.color",
                "not a colour"
            },
            {
                "width: 1.5",
                "              width: 0",
                22,
                "layers.parcels.styles.default.rules[0].stroke.width",
                "above 0"
            },
            {
                "dash:",
                "              dash: [4, 3, 2]",
                21,
                "layers.parcels.styles.default.rules[0].stroke.dash",
                "pairs"
            },
            {
                "dash:",
                "              dash: [4, x]",
                25,
                "layers.parcels.styles.default.rules[0].stroke.dash[1]",
                "not a usable number"
            },
            {
                "color: \"#808080\"",
                "                color: red",
                24,
                "layers.parcels.styles.default.rules[0].stroke.casing.color",
                "not a colour"
            },
            {
                "width: 1.25",
                "                width: x",
                24,
                "layers.parcels.styles.default.rules[0].stroke.casing.width",
                "not a usable number"
            },
            {
                "color: \"#602010\"",
                "              colour: \"#602010\"",
                15,
                "layers.parcels.styles.default.rules[0].stroke.colour",
                "Did you mean \"color\""
            },
            {
                "shape:",
                "              shape: hexagon",
                22,
                "layers.parcels.styles.default.rules[1].symbol.shape",
                "Allowed: circle, square"
            },
            { "size:", "              size: 0", 21, "layers.parcels.styles.default.rules[1].symbol.size", "above 0" },
            {
                "fill: \"#2060c0\"",
                "              fill: 5",
                21,
                "layers.parcels.styles.default.rules[1].symbol.fill",
                "not a colour"
            },
            {
                "color: \"#fffffe\"",
                "                color: x",
                24,
                "layers.parcels.styles.default.rules[1].symbol.stroke.color",
                "not a colour"
            },
            {
                "width: 0.5",
                "                width: x",
                24,
                "layers.parcels.styles.default.rules[1].symbol.stroke.width",
                "not a usable number"
            },
            {
                "shape:",
                "              shap: circle",
                15,
                "layers.parcels.styles.default.rules[1].symbol.shap",
                "Did you mean \"shape\""
            },
        };

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_wrong_key_gives_an_error_at_its_line_and_column(
        string find,
        string newLine,
        int column,
        string path,
        string fragment
    )
    {
        var lines = Base.Split('\n').ToList();
        var index = lines.FindIndex(l => l.TrimStart().StartsWith(find.TrimStart(), StringComparison.Ordinal));
        Assert.True(index >= 0, "the row does not match the base document");
        lines[index] = newLine;
        var text = string.Join('\n', lines);
        var expectedLine = index + 1;

        var result = ConfigurationDocument.Parse(text);

        Assert.False(result.IsValid);
        var all = string.Join(" | ", result.Errors);
        var error = Assert.Single(result.Errors, e => e.Path == path);
        Assert.True(result.Errors.Length >= 1, all);
        Assert.Equal((expectedLine, column), (error.Line, error.Column));
        Assert.Contains(fragment, error.Message);
        Assert.StartsWith(path, error.Message);
        Assert.DoesNotContain("hunter2", error.Message);
        Assert.DoesNotContain("pw@", error.Message);
        Assert.DoesNotContain("Password=", error.Message);
    }
}
