using System;
using System.Globalization;
using System.IO;
using AcadPaletteSetXData.Core;

namespace ACadSmartLeader.Core;

internal sealed class UserSettings
{
    public const string FileName = "settings.json";

    public RegenMode? UpdateOnRegen { get; set; }
    public double? Tolerance { get; set; }
    public bool? Trace { get; set; }

    public static UserSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new UserSettings();
            var json = JsonValue.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new FormatException("Ожидается объект JSON.");
            var settings = new UserSettings();
            if (json["updateOnRegen"] is JsonString text && Enum.TryParse(text.Value, out RegenMode mode) &&
                Enum.IsDefined(typeof(RegenMode), mode))
                settings.UpdateOnRegen = mode;
            if (json["tolerance"] is JsonNumber number &&
                double.TryParse(number.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var tolerance) &&
                tolerance > 0 && !double.IsInfinity(tolerance))
                settings.Tolerance = tolerance;
            if (json["trace"] is JsonBoolean trace) settings.Trace = trace.Value;
            return settings;
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
            error is FormatException || error is ArgumentException)
        {
            System.Diagnostics.Trace.WriteLine("ACadSmartLeader " + path + ": " + error.Message);
            return new UserSettings();
        }
    }

    public UserSettings WithFallback(UserSettings fallback) => new UserSettings
    {
        UpdateOnRegen = UpdateOnRegen ?? fallback.UpdateOnRegen,
        Tolerance = Tolerance ?? fallback.Tolerance,
        Trace = Trace ?? fallback.Trace
    };

    public void Save(string path)
    {
        if (Tolerance.HasValue) TargetGeometry.Tolerance(1, Tolerance);
        var json = new JsonObject();
        if (UpdateOnRegen.HasValue) json.Add("updateOnRegen", new JsonString(UpdateOnRegen.Value.ToString()));
        if (Tolerance.HasValue) json.Add("tolerance", new JsonNumber(Tolerance.Value));
        if (Trace.HasValue) json.Add("trace", JsonBoolean.From(Trace.Value));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json.ToJson());
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}
