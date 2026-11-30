using System;
using System.Collections.Generic;
using System.Linq;

namespace ACadSmartLeader.Core;

/// <summary>The binding precedence is independent of the CAD database and can be verified without a host.</summary>
public static class TargetBinding
{
    public static T? Resolve<T>(T? saved, Func<T, bool> arrowIsOn, Func<T?> underArrow,
        Func<IEnumerable<T>> byDeviceId, out bool arrowOffTarget) where T : class =>
        Resolve(saved, arrowIsOn, underArrow, byDeviceId, out arrowOffTarget, null);

    public static T? Resolve<T>(T? saved, Func<T, bool> arrowIsOn, Func<T?> underArrow,
        Func<IEnumerable<T>> byDeviceId, out bool arrowOffTarget, Func<T?>? byRule) where T : class
    {
        arrowOffTarget = false;
        if (saved != null && arrowIsOn(saved)) return saved;
        var nearby = underArrow();
        if (nearby != null) return nearby;
        // The caller has checked the saved handle and DEVICE_ID. A missed geometry check
        // does not invalidate that link when there is no replacement at the arrow.
        if (saved != null)
        {
            arrowOffTarget = true;
            return saved;
        }
        // COPY can duplicate DEVICE_ID. A non-unique id cannot identify the intended target.
        var matches = byDeviceId().Take(2).ToArray();
        if (matches.Length == 0) return byRule?.Invoke();
        if (matches.Length != 1) return null;
        arrowOffTarget = true;
        return matches[0];
    }

    public static bool SameDevice(string? savedId, string? candidateId) =>
        !string.IsNullOrEmpty(savedId) && string.Equals(savedId, candidateId, StringComparison.OrdinalIgnoreCase);

    public static int? ArrowPriority(string? savedId, string? candidateId, bool ruleMatches) =>
        SameDevice(savedId, candidateId) ? 0 : ruleMatches ? 1 : (int?)null;
}
