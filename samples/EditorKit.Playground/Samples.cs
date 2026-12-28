using System.Text;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Markdown;
using EditorKit.Orbit;
using EditorKit.CSharp;

namespace EditorKit.Playground;

internal sealed class Sample(string name, string language, string icon, string color, int secondLine,
    Func<string> create, EditorLanguage? services = null, bool stress = false, EditorDocument? source = null)
{
    public EditorLanguage? Services => services;
    public bool IsStress => stress;
    private EditorDocument? document = source;
    public string Name => name;
    public string Language => language;
    public string Icon => icon;
    public string Color => color;
    public int SecondLine => secondLine;
    public EditorDocument Document => document ??= new(create());
    public void Restore()
    {
        Document.Replace(default, Document.End, create());
        Document.MarkSaved(Document.Snapshot);
    }

    public static Sample[] Examples()
    {
        var sql = StoreCatalog.PostgreSql();
        var script = JavaScriptLanguage.Create("sql", sql);
        var notebook = MarkdownLanguage.Create(("JSON", PaletteSchema.Language), ("JavaScript", script));
        return
        [
            new("orbit.ts", "TypeScript", "\uE0C7", "Blue", 28, () => Orbit),
            new("palette.json", "JSON", "\uE36D", "Amber", 13, () => Palette, PaletteSchema.Language),
            new("unicode.txt", "Plain text", "\uE103", "Violet", 0, () => Unicode),
            new("scratch.txt", "Plain text", "\uE322", "Muted", 0, () => ""),
            new("100k lines", "Log", "\uE5F8", "Mint", 49999, BuildLog, stress: true),
            new("1 MiB line", "Plain text", "\uE1C5", "Mint", 0, BuildLongLine, stress: true),
            new("routes.orbit", "Orbit", "\uE40C", "Mint", 0, () => Routes,
                OrbitLanguage.Create("Terra", "Luna", "Europa", "Titan", "Triton", "Callisto")),
            new("notebook.md", "Markdown", "\uE322", "Blue", 18, () => Notebook, notebook),
            new("catalog.js", "JavaScript", "\uE0C7", "Amber", 0, () => Catalog, script),
            new("Inventory.cs", "C#", "\uE0F2", "Violet", 9, () => Inventory, CSharpLanguage.Create()),
            new("products.pg.sql", "PostgreSQL", "\uE0B1", "Blue", 0, () => Postgres, sql),
            new("events.ch.sql", "ClickHouse", "\uE50F", "Amber", 0, () => ClickHouse, StoreCatalog.ClickHouse())
        ];
    }

    private const string Inventory = """
        namespace Store;

        public sealed class Product
        {
            public required string Title { get; init; }
            public decimal Price { get; init; }
        }

        public static class Inventory
        {
            public static decimal Quote(Product item,
                int units, decimal discount)
            {
                var subtotal = item.Price * units;
                return subtotal * (1 - discount);
            }

            public static decimal Retail(Product item)
            {
                return Quote(item, 2, 0.15m);
            }

            public static decimal Wholesale(Product item)
            {
                return Quote(item, 50, 0.25m);
            }
        }
        """;

    private const string Postgres = """
        SELECT
            p.title,
            p.price,
            o.quantity
        FROM store.products AS p
        JOIN store.orders AS o
          ON o.product_id = p.id
        WHERE p.tenant_id = :tenantId::integer
          AND p.price >= :minimum
          AND p.category = :category
        ORDER BY p.price DESC
        LIMIT 50;
        """;

    private const string ClickHouse = """
        SELECT
            e.productId,
            e.eventType,
            sum(e.quantity) AS total
        FROM analytics.events AS e FINAL
        PREWHERE e.eventTime >= :since
        WHERE e.eventType = :eventType
        GROUP BY e.productId, e.eventType
        ORDER BY total DESC
        LIMIT 50;
        """;

    private const string Notebook = """
        # Night shift

        ## Editor theme

        ```json
        {
          "name": "Moonrise",
          "version": 2,
          "mode": "Dark",
          "typography": {
            "family": "Mono",
            "size": 15,
            "ligatures": false
          }
        }
        ```

        ## Product catalog

        ```javascript
        const productId = 42;
        const query = sql`
          SELECT p.id, p.title, p.price
          FROM products AS p
          WHERE p.id = ${productId}
            AND p.available = true
        `;
        ```

        ## Order history

        ```javascript
        const recent = sql`
          SELECT o.product_id, o.quantity
          FROM orders AS o
          ORDER BY o.created_at DESC
          LIMIT 10
        `;
        ```
        """;

    private const string Catalog = """
        // Product catalog
        const productId = 42;
        const productLimit = 20;

        const products = sql`
          SELECT p.id,
                 p.title,
                 p.price
          FROM products AS p
          WHERE p.id = ${productId}
          LIMIT ${productLimit}
        `;

        // Recent orders
        const recent = sql`
          SELECT p.title, o.quantity
          FROM products AS p
          JOIN orders AS o
            ON p.id = o.product_id
          ORDER BY o.created_at DESC
          LIMIT ${productLimit}
        `;
        """;

    private const string Routes = """
        # Earth system
        route Sunrise {
          from Terra
          to luna
          speed 11.2
          mode direct
        }

        # Outer planets
        route Nightfall {
          from Europa
          to Titan
          speed 16.8
          mode transfer
        }

        route Horizon {
          from Titan
          to Triton
          speed 19
          mode survey
        }
        """;

    private const string Orbit = """
        // Orbital elements in the ecliptic plane
        export type Vector = {
          x: number;
          y: number;
        };

        interface Orbit {
          name: string;
          radius: number;
          period: number;
          phase: number;
          color: string;
        }

        const TAU = Math.PI * 2;

        export function position(
          body: Orbit,
          days: number,
        ): Vector {
          const turn = days / body.period;
          const angle = TAU * turn + body.phase;
          return {
            x: body.radius * Math.cos(angle),
            y: body.radius * Math.sin(angle),
          };
        }

        // Distance in AU, period in days
        const planets: Orbit[] = [
          {
            name: "Earth",
            radius: 1.0,
            period: 365.25,
            phase: 0.0,
            color: "#69DCC5",
          },
          {
            name: "Mars",
            radius: 1.524,
            period: 687.0,
            phase: 1.7,
            color: "#FF8868",
          },
        ];

        export function trace(
          body: Orbit,
          samples = 96,
        ): Vector[] {
          const path: Vector[] = [];
          const step = body.period / samples;

          for (let i = 0; i <= samples; i++) {
            path.push(position(body, i * step));
          }
          return path;
        }

        const paths = planets.map(p => trace(p));
        """;

    private const string Palette = """
        {
          "name": "Moonrise",
          "version": 2,
          "preview": true,
          "typography": {
            "family": "Mono",
            "size": 15,
            "lineHeight": 1.6,
            "ligatures": false
          },
          "surface": {
            "background": "#14161C",
            "raised": "#1A1D24",
            "edge": "#30343F"
          },
          "text": {
            "normal": "#E8ECF4",
            "secondary": "#B8C0D0",
            "muted": "#919BAF"
          },
          "syntax": {
            "function": "#70DFC3",
            "keyword": "#C4A3FF",
            "string": "#EACE8C",
            "constant": "#FFAB8A",
            "type": "#8BC2F4"
          },
          "inherits": null
        }
        """;

    private const string Unicode = """
        Helsinki     Hyvää iltaa
        Reykjavík    Góða kvöldið
        Київ         Добрий вечір
        Москва       Добрый вечер
        Αθήνα        Καλησπέρα
        東京         こんばんは
        서울         안녕하세요

        Combining accents
        café    café    naïve    Å

        Directional text
        שלום עולם
        مساء الخير

        Grapheme clusters
        👩‍💻  🧑🏽‍🚀  🇨🇦  🏳️‍🌈

        Math
        ∫₀¹ x² dx = ⅓
        """;

    private static string BuildLog()
    {
        var text = new StringBuilder(5_000_000);
        for (var i = 1; i <= 100_000; i++)
        {
            if (i > 1) text.Append('\n');
            text.Append($"[{i:D6}]  orbit/{i % 24:D2}   phase = {i % 360:D3}   t = {i * 16:D7} ms");
        }
        return text.ToString();
    }

    private static string BuildLongLine()
    {
        var text = new StringBuilder(1 << 20);
        for (var i = 0; i < 65_536; i++)
            text.Append($"[{i:X4}]  01234567");
        return text.ToString();
    }
}
