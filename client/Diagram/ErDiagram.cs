using System.Globalization;
using System.Text;
using GranitDb.Client.Models;

namespace GranitDb.Client.Diagram;

/// <summary>Une colonne affichée dans une table du diagramme.</summary>
public record ErRow(string ColumnId, string Name, string DataType, bool IsPrimaryKey, bool IsForeignKey);

/// <summary>Une table du diagramme, à la position (<see cref="X" />, <see cref="Y" />) ; déplaçable.</summary>
public class ErNode
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string TableType { get; init; } = "Table";

    /// <summary>Table d'un autre domaine, reliée au domaine affiché : réduite aux colonnes de ses relations.</summary>
    public bool IsFrontier { get; init; }

    /// <summary>Première ligne de la description de la table, sous son nom (comme la documentation Dataedo).</summary>
    public string? Caption { get; init; }

    /// <summary>Couleur de l'en-tête choisie pour cette table dans le domaine (<c>#rrggbb</c>) ; null : la couleur par défaut (bleu).</summary>
    public string? Color { get; init; }

    /// <summary>La couleur du texte de l'en-tête, lisible sur <see cref="Color" /> ; null quand l'en-tête garde sa couleur par défaut.</summary>
    public string? Ink => Color == null ? null : ErDiagram.InkOn(Color);

    public double HeaderHeight => Caption == null ? ErDiagram.HeaderHeight : ErDiagram.HeaderHeight + ErDiagram.CaptionHeight;

    public IReadOnlyList<ErRow> Rows { get; init; } = [];
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; init; }
    public double Height { get; init; }

    public double RowY(int index)
    {
        return Y + HeaderHeight + (index + 0.5) * ErDiagram.RowHeight;
    }
}

/// <summary>Une relation : la colonne qui référence pointe vers la colonne référencée.</summary>
public record ErEdge(
    string RelationId,
    string ReferencingTableId,
    string ReferencingColumnId,
    string ReferencedTableId,
    string ReferencedColumnId,
    string RelationType,
    IReadOnlyList<(string ReferencingColumnId, string ReferencedColumnId)>? ExtraPairs = null)
{
    /// <summary>Toutes les paires de colonnes (qui référence, référencée) : une seule pour une relation simple.</summary>
    public IEnumerable<(string Referencing, string Referenced)> Pairs() =>
        new[] { (ReferencingColumnId, ReferencedColumnId) }.Concat(ExtraPairs ?? []);
}

/// <summary>Tracé d'une relation : points d'attache et courbe de Bézier.</summary>
public record ErRoute(double X1, double Y1, double X2, double Y2, string Path, bool Vertical = false);

/// <summary>
///     Modèle d'un diagramme entité-relation : tables, relations, placement automatique et exports (SVG autonome,
///     Mermaid). Pur calcul, indépendant de l'affichage : l'interface déplace les nœuds en modifiant X et Y.
/// </summary>
public class ErDiagram
{
    public const double HeaderHeight = 30;
    public const double CaptionHeight = 16;
    public const int MaxCaption = 34;
    public const double RowHeight = 20;
    public const double Margin = 24;
    internal const double ColumnGap = 90;
    internal const double RowGap = 36;

    private readonly Dictionary<string, ErNode> _byId;

    private ErDiagram(List<ErNode> nodes, List<ErEdge> edges)
    {
        Nodes = nodes;
        Edges = edges;
        _byId = nodes.ToDictionary(n => n.Id);
    }

    public IReadOnlyList<ErNode> Nodes { get; }
    public IReadOnlyList<ErEdge> Edges { get; }

    public ErNode? Node(string id)
    {
        return _byId.GetValueOrDefault(id);
    }

    /// <summary>Blanc ou presque noir, selon ce qui se lit le mieux sur le fond <paramref name="color" /> (<c>#rrggbb</c>).</summary>
    public static string InkOn(string color)
    {
        if (color.Length != 7 || color[0] != '#' ||
            !int.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var rgb))
            return "#ffffff";
        double Channel(int v)
        {
            var c = v / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Channel(rgb >> 16 & 255) + 0.7152 * Channel(rgb >> 8 & 255) + 0.0722 * Channel(rgb & 255);
        // Le texte blanc se lit mieux tant que le fond n'est pas franchement clair (seuil d'égalité des contrastes).
        return luminance > 0.179 ? "#1b1b1b" : "#ffffff";
    }

    /// <summary>
    ///     Construit le diagramme des tables dont l'identifiant est dans <paramref name="visible" /> (toutes si
    ///     <c>null</c>). Seules les relations entre deux tables retenues sont gardées. Les nœuds sont placés.
    ///     Les tables de <paramref name="frontier" /> (vue d'un domaine) ne montrent que les colonnes de leurs relations.
    /// </summary>
    public static ErDiagram Build(IEnumerable<TableInfo> tables, ISet<string>? visible = null,
        ISet<string>? frontier = null, bool relatedColumnsOnly = false, ISet<string>? hiddenRelations = null,
        IReadOnlyDictionary<string, string>? tableColors = null)
    {
        var chosen = tables.Where(t => visible == null || visible.Contains(t.Id)).OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        var tableOfColumn = chosen.SelectMany(t => t.Columns.Select(c => (Column: c.Id, Table: t.Id)))
            .ToDictionary(x => x.Column, x => x.Table);

        // Chaque relation est portée par les deux tables qu'elle touche : on la garde une fois.
        var edges = chosen.SelectMany(t => t.Relations).GroupBy(r => r.Id).Select(g => g.First())
            .Where(r => tableOfColumn.ContainsKey(r.FirstId) && tableOfColumn.ContainsKey(r.SecondId))
            .Where(r => hiddenRelations == null || !hiddenRelations.Contains(r.Id))
            .Select(r => new ErEdge(r.Id, tableOfColumn[r.SecondId], r.SecondId, tableOfColumn[r.FirstId], r.FirstId,
                r.RelationType,
                r.ExtraColumns.Where(p => tableOfColumn.ContainsKey(p.FirstId) && tableOfColumn.ContainsKey(p.SecondId))
                    .Select(p => (p.SecondId, p.FirstId)).ToList()))
            .OrderBy(e => e.RelationId, StringComparer.Ordinal).ToList();

        var foreignKeys = edges.SelectMany(e => e.Pairs().Select(p => p.Referencing)).ToHashSet();
        var related = edges.SelectMany(e => e.Pairs().SelectMany(p => new[] { p.Referencing, p.Referenced })).ToHashSet();
        var nodes = chosen.Select(t =>
        {
            var isFrontier = frontier?.Contains(t.Id) == true;
            var ordered = t.Columns.OrderBy(c => c.Position).ToList();
            var shown = isFrontier || relatedColumnsOnly ? ordered.Where(c => related.Contains(c.Id)).ToList() : ordered;
            // Une table sans relation (vue réduite) garde au moins ses clés, sinon ses premières colonnes.
            if (shown.Count == 0 && !isFrontier)
                shown = ordered.Where(c => c.IsPrimaryKey).Concat(ordered.Where(c => !c.IsPrimaryKey)).Take(4).ToList();
            var rows = shown.Select(c => new ErRow(c.Id, c.Name, c.DataType, c.IsPrimaryKey, foreignKeys.Contains(c.Id))).ToList();
            var caption = isFrontier ? null : CaptionOf(t.Description);
            if (string.Equals(caption, t.Name, StringComparison.OrdinalIgnoreCase)) caption = null;
            var header = caption == null ? HeaderHeight : HeaderHeight + CaptionHeight;
            return new ErNode
            {
                Id = t.Id, Name = t.Name, TableType = t.TableType, Rows = rows, IsFrontier = isFrontier, Caption = caption,
                Color = isFrontier ? null : tableColors?.GetValueOrDefault(t.Id),
                Width = WidthOf(t.Name, rows),
                Height = header + Math.Max(1, rows.Count) * RowHeight + 6
            };
        }).ToList();

        var diagram = new ErDiagram(nodes, edges);
        diagram.AutoLayout();
        return diagram;
    }

    /// <summary>Première ligne non vide de la description, tronquée pour tenir sous le nom de la table.</summary>
    private static string? CaptionOf(string? description)
    {
        var line = description?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (string.IsNullOrEmpty(line)) return null;
        return line.Length <= MaxCaption ? line : line[..(MaxCaption - 1)] + "…";
    }

    private static double WidthOf(string name, IReadOnlyList<ErRow> rows)
    {
        var widest = Math.Max(name.Length * 8.5 + 28,
            rows.Count == 0 ? 0 : rows.Max(r => (r.Name.Length + r.DataType.Length) * 7.0 + 64));
        return Math.Clamp(Math.Ceiling(widest), 210, 380);
    }

    /// <summary>
    ///     Place les tables en couches (le référencé à gauche, celui qui référence à droite), en réduisant les croisements
    ///     et la longueur des liens ; les liens qui traversent plusieurs colonnes reçoivent des points de passage entre les
    ///     tables. Les tables sans relation sont rangées en grille sous le graphe. Voir <see cref="ErLayout" />.
    /// </summary>
    public void AutoLayout()
    {
        var result = ErLayout.Run(Nodes, Edges, ColumnGap, RowGap);
        _crossings = result.Crossings;
        _hints.Clear();
        var byRelation = Edges.GroupBy(e => e.RelationId).ToDictionary(g => g.Key, g => g.First());
        foreach (var (edgeId, points) in result.Waypoints)
        {
            var edge = byRelation[edgeId];
            var from = _byId[edge.ReferencingTableId];
            var to = _byId[edge.ReferencedTableId];
            _hints[edgeId] = new RouteHint(points, from.X, from.Y, to.X, to.Y);
        }
    }

    private int _crossings;

    /// <summary>
    ///     Croisements de liens entre colonnes voisines au dernier placement automatique (les liens longs comptent à chaque
    ///     colonne traversée) ; ne suit pas les tables que l'on déplace ensuite.
    /// </summary>
    public int Crossings() => _crossings;

    /// <summary>Points de passage d'un lien long, valables tant que ses deux tables n'ont pas bougé depuis le placement.</summary>
    private sealed record RouteHint(IReadOnlyList<(double Left, double Right, double Y)> Points, double FromX, double FromY, double ToX, double ToY);

    private readonly Dictionary<string, RouteHint> _hints = new();

    /// <summary>
    ///     Ramène le dessin dans les coordonnées positives quand une table a été posée à gauche ou au-dessus de l'origine
    ///     (les exports et le plan mémorisé les attendent ainsi) : tout est décalé d'un bloc. Renvoie le décalage appliqué.
    /// </summary>
    public (double X, double Y) Normalize()
    {
        if (Nodes.Count == 0) return default;
        var (left, top) = (Nodes.Min(n => n.X), Nodes.Min(n => n.Y));
        var (dx, dy) = (left < 0 ? Margin - left : 0, top < 0 ? Margin - top : 0);
        if (dx == 0 && dy == 0) return default;
        foreach (var node in Nodes) (node.X, node.Y) = (node.X + dx, node.Y + dy);
        // Les points de passage des liens longs suivent leurs tables.
        foreach (var (edgeId, hint) in _hints.ToList())
            _hints[edgeId] = new RouteHint(hint.Points.Select(p => (p.Left + dx, p.Right + dx, p.Y + dy)).ToList(),
                hint.FromX + dx, hint.FromY + dy, hint.ToX + dx, hint.ToY + dy);
        return (dx, dy);
    }

    /// <summary>Taille du dessin : la boîte qui contient toutes les tables, marge comprise.</summary>
    public (double Width, double Height) Size()
    {
        if (Nodes.Count == 0) return (2 * Margin, 2 * Margin);
        return (Nodes.Max(n => n.X + n.Width) + Margin, Nodes.Max(n => n.Y + n.Height) + Margin);
    }

    /// <summary>
    ///     Les autres colonnes des relations multi-colonnes qui contiennent <paramref name="columnId" /> : choisir une
    ///     colonne d'une clé composite en montre toutes les colonnes.
    /// </summary>
    public IReadOnlySet<string> SiblingColumns(string columnId)
    {
        return Edges.Where(e => e.ExtraPairs is { Count: > 0 } && e.Pairs().Any(p => p.Referencing == columnId || p.Referenced == columnId))
            .SelectMany(e => e.Pairs().SelectMany(p => new[] { p.Referencing, p.Referenced }))
            .Where(c => c != columnId).ToHashSet();
    }

    /// <summary>Tracé d'une relation, de la ligne de la colonne qui référence à celle de la colonne référencée.</summary>
    public ErRoute? Route(ErEdge edge)
    {
        var from = Node(edge.ReferencingTableId);
        var to = Node(edge.ReferencedTableId);
        if (from == null || to == null) return null;
        // Relation multi-colonnes : un seul tracé, qui part du milieu des lignes de toutes ses colonnes.
        var fromRows = edge.Pairs().Select(p => from.RowY(Math.Max(0, IndexOf(from, p.Referencing)))).ToList();
        var toRows = edge.Pairs().Select(p => to.RowY(Math.Max(0, IndexOf(to, p.Referenced)))).ToList();
        var multi = fromRows.Count > 1;
        var y1 = fromRows.Average();
        var y2 = toRows.Average();

        // Lien long placé par le placement automatique : il passe entre les tables, par ses points de passage.
        if (_hints.TryGetValue(edge.RelationId, out var hint) && hint.FromX == from.X && hint.FromY == from.Y &&
            hint.ToX == to.X && hint.ToY == to.Y && Math.Abs(from.X - to.X) > 1)
        {
            // Le tracé ne tourne que dans les couloirs entre colonnes (au milieu de l'écart) et traverse chaque colonne
            // de passage à la hauteur de son point de passage, libre de table.
            var forward = from.X < to.X;
            var (hx1, hx2) = forward ? (from.X + from.Width, to.X) : (from.X, to.X + to.Width);
            var path = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"M {hx1:0.#} {y1:0.#}"));
            var current = y1;
            var channel = hx1;
            foreach (var (left, right, y) in forward ? hint.Points : hint.Points.Reverse())
            {
                var enter = forward ? left - ColumnGap / 2 : right + ColumnGap / 2;
                channel = forward ? right + ColumnGap / 2 : left - ColumnGap / 2;
                path.Append(CultureInfo.InvariantCulture, $" L {enter:0.#} {current:0.#} L {enter:0.#} {y:0.#} L {channel:0.#} {y:0.#}");
                current = y;
            }

            path.Append(CultureInfo.InvariantCulture, $" L {channel:0.#} {y2:0.#} L {hx2:0.#} {y2:0.#}");
            if (multi) path.Append(Brackets(hx1, hx2, fromRows, toRows));
            return new ErRoute(hx1, y1, hx2, y2, path.ToString());
        }

        // Tables empilées (peu ou pas d'écart horizontal) et séparées verticalement : liens orthogonaux bas -> haut, comme dans Dataedo.
        var hGap = Math.Max(to.X - (from.X + from.Width), from.X - (to.X + to.Width));
        var vGap = Math.Max(to.Y - (from.Y + from.Height), from.Y - (to.Y + to.Height));
        if (vGap >= 20 && vGap > hGap && hGap < 20)
        {
            var down = from.Y < to.Y;
            var xa = Spread(from, edge.RelationId);
            var xb = Spread(to, edge.RelationId);
            var ya = down ? from.Y + from.Height : from.Y;
            var yb = down ? to.Y : to.Y + to.Height;
            var mid = (ya + yb) / 2;
            return new ErRoute(xa, ya, xb, yb, string.Create(CultureInfo.InvariantCulture,
                $"M {xa:0.#} {ya:0.#} L {xa:0.#} {mid:0.#} L {xb:0.#} {mid:0.#} L {xb:0.#} {yb:0.#}"), true);
        }

        double x1, x2, c1, c2;
        var sideBySide = true;
        if (from.X + from.Width + 20 <= to.X)
        {
            (x1, x2) = (from.X + from.Width, to.X);
            var d = Math.Max(40, (x2 - x1) / 2);
            (c1, c2) = (x1 + d, x2 - d);
        }
        else if (to.X + to.Width + 20 <= from.X)
        {
            (x1, x2) = (from.X, to.X + to.Width);
            var d = Math.Max(40, (x1 - x2) / 2);
            (c1, c2) = (x1 - d, x2 + d);
        }
        else
        {
            // Les deux tables se chevauchent en largeur (ou même table) : on sort et on rentre par la droite.
            (x1, x2) = (from.X + from.Width, to.X + to.Width);
            var bulge = Math.Max(x1, x2) + 60;
            (c1, c2) = (bulge, bulge);
            sideBySide = false;
        }

        if (sideBySide)
        {
            var xm = (x1 + x2) / 2;
            var path = string.Create(CultureInfo.InvariantCulture,
                $"M {x1:0.#} {y1:0.#} L {xm:0.#} {y1:0.#} L {xm:0.#} {y2:0.#} L {x2:0.#} {y2:0.#}");
            if (multi) path += Brackets(x1, x2, fromRows, toRows);
            return new ErRoute(x1, y1, x2, y2, path);
        }

        return new ErRoute(x1, y1, x2, y2, string.Create(CultureInfo.InvariantCulture,
            $"M {x1:0.#} {y1:0.#} C {c1:0.#} {y1:0.#}, {c2:0.#} {y2:0.#}, {x2:0.#} {y2:0.#}"));
    }

    /// <summary>
    ///     Relation multi-colonnes : un trait court de chaque ligne de colonne vers une barre verticale, à chaque
    ///     extrémité (le tracé principal part du milieu de la barre).
    /// </summary>
    private static string Brackets(double x1, double x2, IReadOnlyList<double> fromRows, IReadOnlyList<double> toRows)
    {
        var path = new StringBuilder();
        void Side(double x, IReadOnlyList<double> rows, double toward)
        {
            var bar = x + Math.Sign(toward - x) * 8;
            foreach (var y in rows) path.Append(CultureInfo.InvariantCulture, $" M {x:0.#} {y:0.#} L {bar:0.#} {y:0.#}");
            path.Append(CultureInfo.InvariantCulture, $" M {bar:0.#} {rows.Min():0.#} L {bar:0.#} {rows.Max():0.#}");
        }

        Side(x1, fromRows, x2);
        Side(x2, toRows, x1);
        return path.ToString();
    }

    /// <summary>Point d'attache sur le bord haut ou bas, réparti selon la relation pour que les liens ne se superposent pas.</summary>
    private static double Spread(ErNode node, string relationId)
    {
        var hash = 17;
        foreach (var c in relationId) hash = unchecked(hash * 31 + c);
        var slot = (hash & int.MaxValue) % 7;
        return node.X + node.Width * (0.2 + 0.1 * slot);
    }

    private static int IndexOf(ErNode node, string columnId)
    {
        for (var i = 0; i < node.Rows.Count; i++)
            if (node.Rows[i].ColumnId == columnId)
                return i;
        return -1;
    }

    /// <summary>Cardinalité aux extrémités : (côté qui référence, côté référencé).</summary>
    public static (string Referencing, string Referenced) Cardinality(string relationType)
    {
        return relationType switch
        {
            "One-to-One" => ("1", "1"),
            "Many-to-Many" => ("N", "N"),
            _ => ("N", "1")
        };
    }

    // --- Exports ---

    /// <summary>SVG autonome (styles en ligne, fond blanc) : s'ouvre dans un navigateur, un éditeur ou un document.</summary>
    public string ToSvg()
    {
        var (width, height) = Size();
        var inv = CultureInfo.InvariantCulture;
        var svg = new StringBuilder();
        svg.Append(inv, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width:0.#}\" height=\"{height:0.#}\" ")
            .Append(inv, $"viewBox=\"0 0 {width:0.#} {height:0.#}\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"12\">\n");
        svg.Append("<rect width=\"100%\" height=\"100%\" fill=\"#ffffff\"/>\n");

        foreach (var edge in Edges)
        {
            var route = Route(edge);
            if (route == null) continue;
            svg.Append(inv, $"<path d=\"{route.Path}\" fill=\"none\" stroke=\"#607d8b\" stroke-width=\"1.5\"/>\n");
            var (many, one) = Cardinality(edge.RelationType);
            var toRight = route.X2 > route.X1;
            svg.Append(inv, $"<text x=\"{route.X1 + (toRight ? 6 : -6):0.#}\" y=\"{route.Y1 - 5:0.#}\" fill=\"#455a64\" text-anchor=\"{(toRight ? "start" : "end")}\">{many}</text>\n");
            svg.Append(inv, $"<text x=\"{route.X2 + (toRight ? -6 : 6):0.#}\" y=\"{route.Y2 - 5:0.#}\" fill=\"#455a64\" text-anchor=\"{(toRight ? "end" : "start")}\">{one}</text>\n");
        }

        foreach (var node in Nodes)
        {
            svg.Append(inv, $"<g transform=\"translate({node.X:0.#} {node.Y:0.#})\">\n");
            svg.Append(inv, $"<rect width=\"{node.Width:0.#}\" height=\"{node.Height:0.#}\" rx=\"4\" fill=\"#ffffff\" stroke=\"#90a4ae\"/>\n");
            svg.Append(inv, $"<rect width=\"{node.Width:0.#}\" height=\"{node.HeaderHeight}\" rx=\"4\" fill=\"{node.Color ?? (node.TableType == "Table" ? "#1976d2" : "#7b1fa2")}\"/>\n");
            svg.Append(inv, $"<text x=\"10\" y=\"{HeaderHeight / 2 + 4}\" fill=\"{node.Ink ?? "#ffffff"}\" font-weight=\"bold\">{Xml(node.Name)}</text>\n");
            if (node.Caption != null)
                svg.Append(inv, $"<text x=\"10\" y=\"{HeaderHeight + CaptionHeight / 2 + 1}\" fill=\"{node.Ink ?? "#ffffff"}\" font-size=\"11\">{Xml(node.Caption)}</text>\n");
            for (var i = 0; i < node.Rows.Count; i++)
            {
                var row = node.Rows[i];
                var y = node.HeaderHeight + (i + 0.5) * RowHeight + 4;
                var mark = row.IsPrimaryKey ? "PK" : row.IsForeignKey ? "FK" : "";
                svg.Append(inv, $"<text x=\"10\" y=\"{y:0.#}\" fill=\"#bf360c\" font-size=\"10\" font-weight=\"bold\">{mark}</text>\n");
                svg.Append(inv, $"<text x=\"34\" y=\"{y:0.#}\" fill=\"#263238\"{(row.IsPrimaryKey ? " font-weight=\"bold\"" : "")}>{Xml(row.Name)}</text>\n");
                svg.Append(inv, $"<text x=\"{node.Width - 8:0.#}\" y=\"{y:0.#}\" fill=\"#546e7a\" text-anchor=\"end\">{Xml(row.DataType)}</text>\n");
            }

            svg.Append("</g>\n");
        }

        svg.Append("</svg>\n");
        return svg.ToString();
    }

    private static string Xml(string text)
    {
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }

    /// <summary>
    ///     Diagramme Mermaid (<c>erDiagram</c>) : à coller dans une page Markdown de GitHub/GitLab ou dans
    ///     mermaid.live. Les noms sont réduits aux caractères que Mermaid accepte.
    /// </summary>
    public string ToMermaid()
    {
        var names = UniqueNames();
        var text = new StringBuilder("erDiagram\n");
        foreach (var node in Nodes)
        {
            text.Append("    ").Append(names[node.Id]).Append(" {\n");
            var used = new HashSet<string>();
            foreach (var row in node.Rows)
            {
                var column = Identifier(row.Name);
                while (!used.Add(column)) column += "_";
                var keys = string.Join(", ", new[] { row.IsPrimaryKey ? "PK" : null, row.IsForeignKey ? "FK" : null }
                    .Where(k => k != null));
                text.Append("        ").Append(Identifier(row.DataType, "unknown")).Append(' ').Append(column)
                    .Append(keys.Length > 0 ? " " + keys : "").Append('\n');
            }

            text.Append("    }\n");
        }

        foreach (var edge in Edges)
        {
            if (!names.ContainsKey(edge.ReferencedTableId) || !names.ContainsKey(edge.ReferencingTableId)) continue;
            var link = edge.RelationType switch
            {
                "One-to-One" => "||--o|",
                "Many-to-Many" => "}o--o{",
                _ => "||--o{"
            };
            var label = string.Join(", ", edge.Pairs().Select(p =>
                Node(edge.ReferencingTableId)!.Rows.FirstOrDefault(r => r.ColumnId == p.Referencing)?.Name).Where(n => n != null));
            if (label.Length == 0) label = "references";
            text.Append("    ").Append(names[edge.ReferencedTableId]).Append(' ').Append(link).Append(' ')
                .Append(names[edge.ReferencingTableId]).Append(" : \"").Append(label.Replace("\"", "'")).Append("\"\n");
        }

        return text.ToString();
    }

    private Dictionary<string, string> UniqueNames()
    {
        var used = new HashSet<string>();
        var result = new Dictionary<string, string>();
        foreach (var node in Nodes)
        {
            var name = Identifier(node.Name, "table");
            while (!used.Add(name)) name += "_";
            result[node.Id] = name;
        }

        return result;
    }

    /// <summary>Réduit un nom à lettres, chiffres et soulignés (<c>sales.Orders</c> devient <c>sales_Orders</c>).</summary>
    private static string Identifier(string name, string fallback = "col")
    {
        var cleaned = new string(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray()).Trim('_');
        if (cleaned.Length == 0) return fallback;
        return char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
    }
}
