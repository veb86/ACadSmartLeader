using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AcadPaletteSetXData.AutoCAD;
using AcadPaletteSetXData.Core;
using ACadSmartLeader.Core;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace ACadSmartLeader;

internal sealed class DocumentState : IDisposable
{
    private readonly Document document;
    private SchemaSnapshot? evaluatorSource;
    private LabelEvaluator? evaluator;
    private string evaluatorKey = "";
    public SchemaCache Schema { get; }
    public RegenSchedule Schedule { get; } = new RegenSchedule();
    public DocumentState(Document document)
    {
        this.document = document;
        Schema = new SchemaCache(() => AutoCadSchemaNod.Read(document.Database).ToResult());
        document.Database.ObjectModified += ObjectChanged;
        document.Database.ObjectErased += ObjectErased;
        document.Database.ObjectReappended += ObjectChanged;
        document.Database.ObjectUnappended += ObjectChanged;
        document.CommandEnded += CommandEnded;
        document.CommandCancelled += CommandFailed;
        document.CommandFailed += CommandFailed;
    }
    public LabelEvaluator Evaluator(SchemaSnapshot schema, IEnumerable<LabelRule> formats, IEnumerable<EntityDataSnapshot> targets)
    {
        var all = formats.ToArray(); var raw = targets.ToArray();
        var key = string.Join("\n", all.Select(r => LabelRules.RuleJson(r).ToCompactJson()).Distinct().OrderBy(s => s, StringComparer.Ordinal));
        if (schema.Schema == null) key += "\n" + string.Join("\n", raw.SelectMany(t => XDataV2.Read(t, schema).Values)
            .Select(v => v.Id + ":" + string.Join(",", v.Stored.Select(s => s.TypeCode))).Distinct().OrderBy(s => s, StringComparer.Ordinal));
        key += "\n" + CultureInfo.CurrentCulture.Name;
        if (!ReferenceEquals(evaluatorSource, schema) || evaluatorKey != key)
        {
            evaluator = new LabelEvaluator(schema, all, rawTargets: raw); evaluatorSource = schema; evaluatorKey = key;
            Trace("Построен снимок форматов.");
        }
        return evaluator!;
    }
    private void ObjectChanged(object sender, ObjectEventArgs e) => Invalidate(e.DBObject);
    private void ObjectErased(object sender, ObjectErasedEventArgs e) => Invalidate(e.DBObject);
    private void Invalidate(DBObject item)
    {
        if (item is Xrecord || item is DBDictionary) { Schema.Invalidate(); evaluatorSource = null; }
    }
    private void CommandEnded(object sender, CommandEventArgs e)
    {
        if (e.GlobalCommandName == "SL_UPDATE") Schedule.Complete();
        else Schedule.CommandEnded(e.GlobalCommandName, Plugin.Settings.UpdateOnRegen ?? RegenMode.RegenAll);
        if (new[] { "U", "UNDO", "REDO", "MREDO" }.Contains(e.GlobalCommandName, StringComparer.OrdinalIgnoreCase))
        { Schema.Invalidate(); evaluatorSource = null; }
    }
    private void CommandFailed(object sender, CommandEventArgs e)
    { if (e.GlobalCommandName == "SL_UPDATE") Schedule.Complete(); }
    public void Trace(string message)
    { if (Plugin.TraceEnabled) document.Editor.WriteMessage("\n[ACadSmartLeader] " + message); }
    public void Dispose()
    {
        document.Database.ObjectModified -= ObjectChanged; document.Database.ObjectErased -= ObjectErased;
        document.Database.ObjectReappended -= ObjectChanged; document.Database.ObjectUnappended -= ObjectChanged;
        document.CommandEnded -= CommandEnded; document.CommandCancelled -= CommandFailed; document.CommandFailed -= CommandFailed;
        Schedule.Clear();
    }
}
