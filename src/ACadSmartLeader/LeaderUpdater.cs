using System;
using System.Collections.Generic;
using System.Linq;
using AcadPaletteSetXData.Core;
using ACadSmartLeader.Core;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace ACadSmartLeader;

internal static class LeaderUpdater
{
    public static IEnumerable<ObjectId> All(Transaction tr, Database db)
    {
        var table = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        foreach (ObjectId id in table)
        {
            var record = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
            if (!record.IsLayout || record.IsFromExternalReference) continue;
            foreach (ObjectId entity in record)
                if (!entity.IsErased && entity.ObjectClass.IsDerivedFrom(Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(MLeader)))) yield return entity;
        }
    }
    public static bool Arrow(MLeader leader, out Point3d arrow)
    {
        var lines = Lines(leader);
        arrow = Point3d.Origin;
        if (lines.Length != 1) return false;
        arrow = leader.GetFirstVertex(lines[0]); return true;
    }
    public static int[] Lines(MLeader leader) => leader.GetLeaderIndexes().Cast<int>()
        .SelectMany(index => leader.GetLeaderLineIndexes(index).Cast<int>()).ToArray();
    public static void Run(Document document, IEnumerable<ObjectId>? selected, bool force)
    {
        var db = document.Database; var ed = document.Editor;
        var state = Plugin.For(document);
        var trace = Plugin.TraceEnabled ? (Action<string>)state.Trace : null;
        var verification = trace == null ? null : new List<(ObjectId Id, string Handle, string Expected)>();
        var total = 0; var changed = 0; var unchanged = 0; var rebound = 0; var detached = 0; var errors = 0; var skipped = 0; var manual = 0;
        void Warn(string text) => ed.WriteMessage("\n" + text);
        void Step(int number, string handle, string message) => trace?.Invoke($"SL_UPDATE [{number}/6] {handle} {message}");
        trace?.Invoke("SL_UPDATE: начало протокола, Force=" + force + ".");

        try
        {
            using var tr = db.TransactionManager.StartTransaction();
            var rules = NodLabelStore.Read(tr, db, out _); var schema = state.Schema.Get();
            var resolver = new TargetResolver(tr, db, schema);
            var work = new List<(MLeader Leader, LeaderData Data, Entity? Target, ObjectValues? Source, LabelRule? Rule)>();
            if (schema.Schema == null) Warn("В чертеже нет схемы VELEC: значения выводятся без справочников и точности.");
            foreach (var id in (selected ?? All(tr, db)).Distinct())
            {
                if (id.IsNull || id.IsErased || !(tr.GetObject(id, OpenMode.ForRead) is MLeader leader)) continue;
                var handle = leader.Handle.ToString();
                if (!LeaderFactory.TryData(leader, out var data, out var error) || data == null)
                {
                    if (trace != null) Step(1, handle, error == null ? "BobrovLeader XDATA отсутствует." : "BobrovLeader XDATA ошибочен: " + error);
                    if (error != null) { total++; errors++; Warn(handle + ": " + error); }
                    continue;
                }
                total++;
                if (trace != null) Step(1, handle, "BobrovLeader XDATA v1, STATE=" + data.State + ", RULE=" + UpdateDiagnostics.Quote(data.Rule) + ".");
                if (leader.ContentType != ContentType.MTextContent) { errors++; Skip("требуется содержимое MText."); continue; }
                if (((LayerTableRecord)tr.GetObject(leader.LayerId, OpenMode.ForRead)).IsLocked)
                { skipped++; Skip("слой заблокирован; пропущена."); continue; }
                var owner = tr.GetObject(leader.OwnerId, OpenMode.ForRead) as BlockTableRecord;
                if (owner?.IsLayout != true || owner.IsFromExternalReference)
                { skipped++; if (trace != null) Step(1, handle, "Пропущена: выноска вне пространства листа/модели."); continue; }
                if (!Arrow(leader, out var arrow)) { errors++; Skip("требуется ровно одна стрелка."); continue; }

                if (trace != null) Step(2, handle, "Сохранены TARGET=" + data.Target + ", TARGET_ID=" + UpdateDiagnostics.Quote(data.TargetId) + ".");
                Action<string>? targetTrace = trace == null ? null : message => Step(2, handle, message);
                var target = resolver.Resolve(data, arrow, leader.OwnerId, TargetGeometry.Tolerance(leader.TextHeight, Plugin.Settings.Tolerance),
                    rules, out var offTarget, targetTrace);
                if (target == null)
                {
                    if (trace != null)
                    {
                        Step(2, handle, "Цель не найдена.");
                        Step(3, handle, "Чтение пропущено: цель не найдена.");
                    }
                    work.Add((leader, data, null, null, null));
                    continue;
                }
                if (offTarget) Warn(handle + ": стрелка вне допуска цели " + target.Handle + ".");
                try
                {
                    var source = resolver.Values(target);
                    if (source.Format == XDataFormat.None) Warn(handle + ": у цели нет данных.");
                    var rule = rules.Select(data.Rule, source.Template, source.EntityType)?.WithFormats(data.Top, data.Bottom);
                    if (trace != null)
                    {
                        Step(2, handle, "Найден " + target.Handle + " (" + source.EntityType + "), Template=" +
                            UpdateDiagnostics.Quote(source.Template) + ", DeviceID=" + UpdateDiagnostics.Quote(source.DeviceId) +
                            ", правило=" + UpdateDiagnostics.Quote(rule?.Id) + ".");
                        foreach (var line in UpdateDiagnostics.Source(resolver.Snapshot(target), source)) Step(3, handle, line);
                    }
                    work.Add((leader, data, target, source, rule));
                }
                catch (AcException readError)
                {
                    errors++;
                    Warn(handle + ": не удалось прочитать цель " + target.Handle + ": " + readError.Message);
                    if (trace != null) Step(3, handle, $"Ошибка чтения {target.Handle}: {readError.ErrorStatus} {readError.Message}");
                }

                void Skip(string message)
                {
                    Warn(handle + ": " + message);
                    if (trace != null) Step(1, handle, message);
                }
            }

            var evaluator = state.Evaluator(schema, work.Where(w => w.Rule != null).Select(w => w.Rule!), resolver.Snapshots);
            var calculations = new Dictionary<ObjectId, ObjectCalculation>();
            foreach (var item in work)
            {
                var leader = item.Leader; var currentText = LeaderFactory.Text(leader);
                var handle = leader.Handle.ToString();
                LabelText? label = null;
                if (item.Target != null && item.Rule != null)
                {
                    if (!calculations.TryGetValue(item.Target.ObjectId, out var calculation))
                        calculations.Add(item.Target.ObjectId, calculation = evaluator.Calculate(resolver.Snapshot(item.Target)));
                    label = evaluator.Evaluate(calculation, item.Rule);
                    foreach (var error in label.Errors) Warn(handle + ": " + error);
                    if (trace != null)
                    {
                        foreach (var line in UpdateDiagnostics.Formulas(evaluator, calculation, item.Rule)) Step(4, handle, line);
                        Step(4, handle, "Полки TOP=" + UpdateDiagnostics.Quote(label.Top) + ", BOTTOM=" + UpdateDiagnostics.Quote(label.Bottom) + ".");
                    }
                }
                else if (trace != null) Step(4, handle, item.Target == null ? "Пропущено: цель не найдена." : "Пропущено: правило не найдено.");

                var deviceId = item.Source?.Format == XDataFormat.None ? item.Data.TargetId : item.Source?.DeviceId;
                var plan = new LeaderUpdatePlan(item.Data, currentText, item.Target?.Handle.ToString(), deviceId, label, force);
                if (item.Source != null && item.Rule == null)
                { plan.Data.State = LeaderState.FormatError; Warn(handle + ": правило не найдено для шаблона " + item.Source.Template); }
                if (plan.Data.State == LeaderState.Detached) { detached++; Warn(handle + ": отвязана; цель " + item.Data.Target + "."); }
                if (plan.Data.State == LeaderState.FormatError) errors++;
                if (plan.Data.State == LeaderState.ManualText) { manual++; Warn(handle + ": ручной текст сохранён."); }
                if (plan.Rebound) { rebound++; Warn(handle + ": перепривязана: " + item.Data.Target + " → " + plan.Data.Target); }

                verification?.Add((leader.ObjectId, handle, plan.Text));
                var needsWrite = plan.Changed || !plan.Data.SameAs(item.Data);
                if (trace != null) Step(5, handle, "Старый MText=" + UpdateDiagnostics.Quote(currentText) +
                    ", ожидаемый MText=" + UpdateDiagnostics.Quote(plan.Text) + ", STATE=" + plan.Data.State + ".");
                if (!needsWrite)
                {
                    unchanged++;
                    if (trace != null) Step(5, handle, "Запись не требуется.");
                    continue;
                }
                try
                {
                    plan.Data.Write(); // Validate before opening the leader for write.
                    tr.GetObject(leader.ObjectId, OpenMode.ForWrite);
                    if (currentText != plan.Text)
                    {
                        using var text = leader.MText; text.Contents = plan.Text; leader.MText = text;
                        if (label != null) LeaderFactory.SetAttachment(leader, label);
                    }
                    LeaderFactory.WriteData(tr, db, leader, plan.Data); changed++;
                    if (trace != null) Step(5, handle, currentText != plan.Text ? "MText и XDATA записаны в транзакции." : "XDATA записан, MText сохранён.");
                }
                catch (Exception writeError) when (writeError is AcException || writeError is FormatException || writeError is InvalidOperationException)
                {
                    if (trace != null) Step(5, handle, "Ошибка записи: " + writeError.Message);
                    throw;
                }
            }

            tr.Commit();
            trace?.Invoke("SL_UPDATE: Commit выполнен. Целей прочитано: " + resolver.Snapshots.Count() + ", расчётов объектов: " + calculations.Count + ".");
        }
        catch (Exception error) when (error is AcException || error is FormatException || error is InvalidOperationException || error is ArgumentException)
        {
            trace?.Invoke("SL_UPDATE [6/6] Проверка после Commit пропущена из-за ошибки транзакции: " + error.Message);
            throw;
        }

        if (verification != null)
        {
            // The write transaction and its DBObject wrappers are closed before reopening by ObjectId.
            using var check = db.TransactionManager.StartOpenCloseTransaction();
            foreach (var entry in verification)
            {
                try
                {
                    var leader = (MLeader)check.GetObject(entry.Id, OpenMode.ForRead);
                    var actual = LeaderFactory.Text(leader);
                    var equal = string.Equals(entry.Expected, actual, StringComparison.Ordinal);
                    Step(6, entry.Handle, (equal ? "OK" : "MISMATCH") + ": MText после Commit=" + UpdateDiagnostics.Quote(actual) +
                        ", ожидаемый=" + UpdateDiagnostics.Quote(entry.Expected) + ".");
                }
                catch (AcException readError)
                {
                    Step(6, entry.Handle, $"ERROR: чтение после Commit: {readError.ErrorStatus} {readError.Message}");
                }
            }
        }
        Warn($"Выносок: {total}, изменено: {changed}, без изменений: {unchanged}, перепривязано: {rebound}, отвязано: {detached}, ошибок: {errors}, ручной текст: {manual}, пропущено: {skipped}.");
        if (detached + errors + manual > 0) Warn("Выбрать проблемные выноски: SL_SELECT_PROBLEMS.");
    }
}
