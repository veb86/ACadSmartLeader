using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AcadPaletteSetXData.AutoCAD;
using AcadPaletteSetXData.Core;
using ACadSmartLeader.Core;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace ACadSmartLeader;

/// <summary>Run-local snapshots and spatial candidates. Searches layout records, including offscreen entities.</summary>
internal sealed class TargetResolver
{
    private readonly Transaction tr;
    private readonly Database db;
    private readonly SchemaSnapshot schema;
    private readonly AutoCadDataReader reader;
    private readonly Dictionary<ObjectId, EntityDataSnapshot> snapshots = new Dictionary<ObjectId, EntityDataSnapshot>();
    private readonly Dictionary<ObjectId, ObjectValues> values = new Dictionary<ObjectId, ObjectValues>();
    private readonly Dictionary<ObjectId, SpaceTargets> indexes = new Dictionary<ObjectId, SpaceTargets>();
    public TargetResolver(Transaction tr, Database db, SchemaSnapshot schema)
    {
        this.tr = tr; this.db = db; this.schema = schema;
        reader = new AutoCadDataReader(tr);
    }
    public EntityDataSnapshot Snapshot(Entity target)
    {
        if (!snapshots.TryGetValue(target.ObjectId, out var snapshot)) snapshots.Add(target.ObjectId, snapshot = reader.ReadEntity(target));
        return snapshot;
    }
    public ObjectValues Values(Entity target)
    {
        if (!values.TryGetValue(target.ObjectId, out var result)) values.Add(target.ObjectId, result = XDataV2.Read(Snapshot(target), schema));
        return result;
    }
    public IEnumerable<EntityDataSnapshot> Snapshots => snapshots.Values;
    public Entity? ByHandle(string handle, ObjectId owner, Action<string>? trace = null)
    {
        if (!ulong.TryParse(handle, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number) || number == 0)
        {
            trace?.Invoke("TARGET пуст или равен нулю, либо handle повреждён.");
            return null;
        }
        try
        {
            if (!db.TryGetObjectId(new Handle(unchecked((long)number)), out var id) || !Readable(id))
            {
                trace?.Invoke("TARGET отсутствует в базе или удалён.");
                return null;
            }
            if (tr.GetObject(id, OpenMode.ForRead) is Entity entity && entity.OwnerId == owner) return entity;
            trace?.Invoke("TARGET не является объектом в пространстве выноски.");
        }
        catch (AcException error)
        {
            trace?.Invoke("Ошибка открытия TARGET: " + error.ErrorStatus + " " + error.Message);
        }
        return null;
    }

    public Entity? Resolve(LeaderData data, Point3d arrow, ObjectId owner, double tolerance, LabelRules rules,
        out bool arrowOffTarget, Action<string>? trace = null)
    {
        var saved = ByHandle(data.Target, owner, trace);
        Entity? savedWithoutData = null;
        if (saved != null)
        {
            try
            {
                var source = Values(saved);
                if (source.Format == XDataFormat.None ||
                    (data.TargetId.Length != 0 && !TargetBinding.SameDevice(data.TargetId, source.DeviceId)))
                {
                    if (source.Format == XDataFormat.None) savedWithoutData = saved;
                    trace?.Invoke($"TARGET {saved.Handle} отклонён: XDATA={source.Format}, DEVICE_ID={source.DeviceId}.");
                    saved = null;
                }
            }
            catch (AcException error)
            {
                trace?.Invoke($"Ошибка чтения TARGET {saved!.Handle}: {error.ErrorStatus} {error.Message}.");
                saved = null;
            }
        }

        var rule = rules.Find(data.Rule);
        var allowRule = saved != null || data.TargetId.Length == 0;
        var hasRuleFilter = rule != null && (rule.Templates.Count != 0 || rule.EntityTypes.Count != 0);
        if (trace != null)
            trace("Окно поиска: стрелка WCS=" + arrow + ", допуск=" +
                tolerance.ToString("R", CultureInfo.InvariantCulture) + ", правило=" + (rule?.Id ?? "авто") + ".");

        var found = TargetBinding.Resolve(saved, OnSaved, SearchArrow, SearchDevice, out arrowOffTarget,
            !allowRule && hasRuleFilter ? SearchRule : null);
        if (arrowOffTarget && saved != null)
            trace?.Invoke("Сохранён TARGET " + saved.Handle + ": совпадений под стрелкой нет.");
        if (found != null || savedWithoutData == null || !OnSaved(savedWithoutData)) return found;

        // When the original still lies under the arrow, preserve the rule's empty-text behavior.
        trace?.Invoke("Исходный объект под стрелкой сохранён, BobrovXDATA отсутствует.");
        return savedWithoutData;

        bool MatchesRule(TargetEntry entry) => rule?.Accepts(entry.Template, entry.EntityType) ??
            (rules.Select(data.Rule, entry.Template, entry.EntityType) != null);

        bool OnSaved(Entity target)
        {
            var distance = Distance(target, arrow);
            trace?.Invoke($"TARGET {target.Handle}: расстояние до стрелки={distance:R}, в допуске={distance <= tolerance}.");
            return distance <= tolerance;
        }

        Entity? SearchArrow()
        {
            var target = At(arrow, owner, tolerance, entry =>
                TargetBinding.ArrowPriority(data.TargetId, entry.DeviceId, allowRule && MatchesRule(entry)));
            trace?.Invoke("Под стрелкой по настройкам: " + (target == null ? "совпадений нет." : target.Handle.ToString()));
            return target;
        }

        IEnumerable<Entity> SearchDevice()
        {
            if (data.TargetId.Length == 0) return Enumerable.Empty<Entity>();
            var matches = Index(owner).ByDevice(data.TargetId).Select(id => Open(tr, id)).OfType<Entity>().ToArray();
            trace?.Invoke($"Поиск DEVICE_ID в пространстве: совпадений {(matches.Length == 2 ? "не менее " : "")}{matches.Length}.");
            return matches;
        }

        Entity? SearchRule()
        {
            var target = At(arrow, owner, tolerance, entry => MatchesRule(entry) ? 0 : (int?)null);
            trace?.Invoke("Под стрелкой по шаблону/типу правила: " + (target == null ? "совпадений нет." : target.Handle.ToString()));
            return target;
        }
    }

    public Entity? At(Point3d arrow, ObjectId owner, double tolerance, IEnumerable<ObjectId>? visible = null)
    {
        if (visible == null) return At(arrow, owner, tolerance, _ => 0);

        var filter = new HashSet<ObjectId>(visible);
        return SelectAt(VisibleTargets(), arrow, tolerance);

        IEnumerable<(Entity Entity, int Order, int Priority)> VisibleTargets()
        {
            var order = 0;
            foreach (var id in InDrawOrder(owner))
            {
                order++;
                if (!filter.Contains(id) || !(Open(tr, id) is Entity entity) || !NearExtents(entity, arrow, tolerance) ||
                    Values(entity).Format != XDataFormat.V2) continue;
                yield return (entity, order, 0);
            }
        }
    }

    private Entity? At(Point3d arrow, ObjectId owner, double tolerance, Func<TargetEntry, int?> priority)
    {
        var index = Index(owner);
        return SelectAt(Candidates(), arrow, tolerance);

        IEnumerable<(Entity Entity, int Order, int Priority)> Candidates()
        {
            foreach (var entry in index.Window.Crossing(Point(arrow), tolerance).Concat(index.WithoutExtents))
            {
                var rank = priority(entry);
                if (rank.HasValue && Open(tr, entry.Id) is Entity entity)
                    yield return (entity, entry.Order, rank.Value);
            }
        }
    }

    private Entity? SelectAt(IEnumerable<(Entity Entity, int Order, int Priority)> source, Point3d arrow, double tolerance)
    {
        var found = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<TargetCandidate>();
        foreach (var (entity, order, priority) in source)
        {
            var handle = entity.Handle.ToString();
            found[handle] = entity;
            candidates.Add(new TargetCandidate(handle, Distance(entity, arrow), order, priority));
        }
        var nearest = TargetGeometry.Nearest(candidates, tolerance);
        return nearest == null ? null : found[nearest.Handle];
    }

    private IEnumerable<ObjectId> InDrawOrder(ObjectId owner)
    {
        var space = (BlockTableRecord)tr.GetObject(owner, OpenMode.ForRead);
        if (space.DrawOrderTableId.IsNull)
        {
            foreach (ObjectId id in space) yield return id;
            yield break;
        }
        var drawOrder = (DrawOrderTable)tr.GetObject(space.DrawOrderTableId, OpenMode.ForRead);
        using var sorted = drawOrder.GetFullDrawOrder(0);
        foreach (ObjectId id in sorted) yield return id;
    }

    private SpaceTargets Index(ObjectId owner)
    {
        if (indexes.TryGetValue(owner, out var index)) return index;
        var boxes = new List<(TargetBounds, TargetEntry)>();
        var withoutExtents = new List<TargetEntry>();
        var devices = new Dictionary<string, (ObjectId First, ObjectId Second)>(StringComparer.OrdinalIgnoreCase);
        using var ids = InDrawOrder(owner).GetEnumerator();
        var order = 0;
        var more = ids.MoveNext();
        // Release native object wrappers in batches even when most of the layout has no palette data.
        while (more)
        {
            using var scan = db.TransactionManager.StartOpenCloseTransaction();
            for (var batch = 0; batch < 1024 && more; batch++, more = ids.MoveNext())
            {
                var entity = Open(scan, ids.Current);
                order++;
                if (entity == null) continue;
                try
                {
                    using var buffer = entity.GetXDataForApplication(DrawingNames.RegApp);
                    if (buffer == null) continue;
                    var xdata = AutoCadDataReader.Copy(buffer, new List<string>());
                    if (XDataV2.FormatOf(xdata) != XDataFormat.V2) continue;
                    var source = XDataV2.Read(new EntityDataSnapshot("", entity.GetType().Name, xdata, Array.Empty<DataRecord>()), schema);
                    var entry = new TargetEntry(ids.Current, order, source.DeviceId, source.Template, source.EntityType);
                    if (!string.IsNullOrEmpty(entry.DeviceId))
                    {
                        if (!devices.TryGetValue(entry.DeviceId!, out var match)) devices.Add(entry.DeviceId!, (entry.Id, ObjectId.Null));
                        else if (match.Second.IsNull && match.First != entry.Id) devices[entry.DeviceId!] = (match.First, entry.Id);
                    }
                    if (Bounds(entity) is TargetBounds bounds) boxes.Add((bounds, entry));
                    else withoutExtents.Add(entry);
                }
                catch (AcException) { /* An unreadable object cannot be a recovery candidate. */ }
            }
        }
        index = new SpaceTargets(new TargetSpatialIndex<TargetEntry>(boxes), withoutExtents, devices);
        indexes.Add(owner, index);
        return index;
    }

    private static bool Readable(ObjectId id) => !id.IsNull && id.IsValid && !id.IsErased && !id.IsEffectivelyErased;

    private static Entity? Open(Transaction transaction, ObjectId id)
    {
        try { return Readable(id) ? transaction.GetObject(id, OpenMode.ForRead) as Entity : null; }
        catch (AcException) { return null; }
    }

    private static Point3 Point(Point3d point) => new Point3(point.X, point.Y, point.Z);

    private static TargetBounds? Bounds(Entity entity)
    {
        try
        {
            var box = entity.GeometricExtents;
            return new TargetBounds(Point(box.MinPoint), Point(box.MaxPoint));
        }
        catch (AcException) { return null; }
    }

    private static bool NearExtents(Entity entity, Point3d point, double tolerance) =>
        !(Bounds(entity) is TargetBounds bounds) || TargetGeometry.ClosestOnBox(Point(point), bounds.Min, bounds.Max).DistanceTo(Point(point)) <= tolerance;

    private readonly struct TargetEntry
    {
        public ObjectId Id { get; }
        public int Order { get; }
        public string? DeviceId { get; }
        public string? Template { get; }
        public string EntityType { get; }
        public TargetEntry(ObjectId id, int order, string? deviceId, string? template, string entityType)
        { Id = id; Order = order; DeviceId = deviceId; Template = template; EntityType = entityType; }
    }

    private sealed class SpaceTargets
    {
        public TargetSpatialIndex<TargetEntry> Window { get; }
        public IReadOnlyList<TargetEntry> WithoutExtents { get; }
        private readonly Dictionary<string, (ObjectId First, ObjectId Second)> devices;

        public SpaceTargets(TargetSpatialIndex<TargetEntry> window, IReadOnlyList<TargetEntry> withoutExtents,
            Dictionary<string, (ObjectId First, ObjectId Second)> devices)
        { Window = window; WithoutExtents = withoutExtents; this.devices = devices; }

        public IEnumerable<ObjectId> ByDevice(string id)
        {
            if (!devices.TryGetValue(id, out var match)) yield break;
            yield return match.First;
            if (!match.Second.IsNull) yield return match.Second;
        }
    }

    public double Distance(Entity entity, Point3d point) => Closest(entity, point).DistanceTo(point);
    public Point3d Closest(Entity entity, Point3d point) => Closest(entity, point, Matrix3d.Identity, 0, new HashSet<ObjectId>());
    private Point3d Closest(Entity entity, Point3d point, Matrix3d transform, int depth, HashSet<ObjectId> path)
    {
        try
        {
            if (entity is Curve curve)
            {
                if (depth == 0) return curve.GetClosestPointTo(point, false);
                // Transform the actual curve, to measure in world space. This
                // handles nonuniformly scaled block inserts without choosing the wrong world-space point.
                using var world = curve.GetTransformedCopy(transform);
                if (world is Curve worldCurve) return worldCurve.GetClosestPointTo(point, false);
            }
            if (entity is BlockReference block && depth < 4 && path.Add(block.BlockTableRecord))
            {
                try
                {
                    var definition = (BlockTableRecord)tr.GetObject(block.BlockTableRecord, OpenMode.ForRead);
                    var points = new List<Point3d>();
                    foreach (ObjectId child in definition)
                    {
                        if (child.IsErased) continue;
                        var item = tr.GetObject(child, OpenMode.ForRead) as Entity;
                        if (item is Curve || item is BlockReference)
                            points.Add(Closest(item, point, transform * block.BlockTransform, depth + 1, path));
                    }
                    if (points.Count > 0) return points.OrderBy(p => p.DistanceTo(point)).First();
                }
                finally { path.Remove(block.BlockTableRecord); }
            }
            var extents = entity.GeometricExtents; extents.TransformBy(transform);
            return BoxPoint(extents, point);
        }
        catch (AcException) { return new Point3d(double.MaxValue / 4, double.MaxValue / 4, double.MaxValue / 4); }
    }
    private static Point3d BoxPoint(Extents3d box, Point3d p)
    {
        var result = TargetGeometry.ClosestOnBox(new Point3(p.X, p.Y, p.Z),
            new Point3(box.MinPoint.X, box.MinPoint.Y, box.MinPoint.Z), new Point3(box.MaxPoint.X, box.MaxPoint.Y, box.MaxPoint.Z));
        return new Point3d(result.X, result.Y, result.Z);
    }
}
