using ACadSmartLeader.Core;
using Xunit;

namespace ACadSmartLeader.Core.Tests;

public sealed class UserSettingsTests
{
    [Theory]
    [InlineData("{\"trace\":true,\"updateOnRegen\":\"Off\",\"tolerance\":0.25}", true, RegenMode.Off, 0.25)]
    [InlineData("{\"trace\":false,\"updateOnRegen\":null,\"tolerance\":null}", false, RegenMode.Regen, 0.5)]
    [InlineData("{\"trace\":true,\"updateOnRegen\":\"bad\",\"tolerance\":1e999}", true, RegenMode.Regen, 0.5)]
    [InlineData("{\"trace\":\"true\",\"tolerance\":-1}", null, RegenMode.Regen, 0.5)]
    [InlineData("{", null, RegenMode.Regen, 0.5)]
    [InlineData(null, null, RegenMode.Regen, 0.5)]
    public void InstallationSettingsOverrideProfileFieldByField(string? json, bool? trace,
        RegenMode mode, double tolerance)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var installationPath = Path.Combine(directory.FullName, UserSettings.FileName);
            var profilePath = Path.Combine(directory.FullName, "profile", UserSettings.FileName);
            if (json != null) File.WriteAllText(installationPath, json);
            new UserSettings { UpdateOnRegen = RegenMode.Off }.Save(profilePath);
            new UserSettings { UpdateOnRegen = RegenMode.Regen, Tolerance = 0.5 }.Save(profilePath);

            var profile = UserSettings.Load(profilePath);
            var settings = UserSettings.Load(installationPath).WithFallback(profile);

            Assert.Equal(trace, settings.Trace);
            Assert.Equal(mode, settings.UpdateOnRegen);
            Assert.Equal(tolerance, settings.Tolerance);
            Assert.Equal(RegenMode.Regen, profile.UpdateOnRegen);
            Assert.Equal(json, File.Exists(installationPath) ? File.ReadAllText(installationPath) : null);
        }
        finally { directory.Delete(recursive: true); }
    }
}
