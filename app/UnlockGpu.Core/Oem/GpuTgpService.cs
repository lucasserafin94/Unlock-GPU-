using System.Globalization;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Nvml;
using UnlockGpu.Core.Services;

namespace UnlockGpu.Core.Oem;

/// <summary>GPU power set in the laptop firmware.</summary>
/// <param name="CtgpOffsetW">Configurable TGP in W above the base TGP (0 while cTGP is off).</param>
/// <param name="DynamicBoostW">Dynamic Boost in W on top of it (0 = off).</param>
/// <param name="CtgpOn">False when cTGP is off: the laptop decides the power.</param>
public readonly record struct TgpSetting(int CtgpOffsetW, int DynamicBoostW, bool CtgpOn = true)
{
    /// <summary>cTGP off, with or without Dynamic Boost.</summary>
    public static TgpSetting Off(int dynamicBoostW) => new(0, dynamicBoostW, false);
}

/// <summary>
/// "I want X watts": turns a GPU power target into the firmware's cTGP and Dynamic Boost offsets. The range goes from
/// the base TGP to the ceiling the card itself reports through NVML, so a target can never ask for more than that.
/// The firmware accepting the values does not prove the GPU draws them: see <see cref="PowerDeliveryCheck"/>.
/// </summary>
public sealed class GpuTgpService
{
    readonly IOemPowerService _oem;
    readonly IGpu _gpu;
    readonly WriteGate? _gate;
    readonly Func<bool> _acceptUnverifiedBoard;

    /// <summary>Creates the service.</summary>
    /// <param name="oem">Laptop firmware.</param>
    /// <param name="gpu">GPU (base TGP and ceiling).</param>
    /// <param name="gate">Refuses writes while a tune or a measurement runs (optional).</param>
    /// <param name="acceptUnverifiedBoard">True when the user accepted writing on a board that was not tested.</param>
    public GpuTgpService(IOemPowerService oem, IGpu gpu, WriteGate? gate = null, Func<bool>? acceptUnverifiedBoard = null)
    {
        ArgumentNullException.ThrowIfNull(oem);
        ArgumentNullException.ThrowIfNull(gpu);
        _oem = oem;
        _gpu = gpu;
        _gate = gate;
        _acceptUnverifiedBoard = acceptUnverifiedBoard ?? (() => false);
    }

    /// <summary>Selectable targets in W (base TGP .. card ceiling), or null when the driver does not report both. Pure.</summary>
    public static (int BaseW, int CeilingW)? RangeOf(GpuInfo? info)
    {
        if (info == null || double.IsNaN(info.DefaultLimitW) || double.IsNaN(info.MaxLimitW)) return null;
        int floor = (int)Math.Ceiling(info.DefaultLimitW), ceiling = (int)Math.Floor(info.MaxLimitW);
        ceiling = Math.Min(ceiling, floor + UniwillOemPowerService.CtgpOffsetMaxW);
        return floor > 0 && ceiling > floor ? (floor, ceiling) : null;
    }

    /// <summary>
    /// Offsets for a target. Below the ceiling the whole target is cTGP and Dynamic Boost is off, because Boost only
    /// arrives when the CPU has power to spare: the GPU may use exactly the requested power. At the ceiling Boost is
    /// added as well; firmware that keeps cTGP below the ceiling still gets there, and the card enforces the ceiling. Pure.
    /// </summary>
    public static TgpSetting Plan(int targetW, int baseW, int ceilingW) =>
        new(targetW - baseW, targetW == ceilingW ? Math.Min(UniwillOemPowerService.DbOffsetMaxW, targetW - baseW) : 0);

    /// <summary>Sets the GPU power target.</summary>
    public ApplyResult ApplyTarget(int targetW)
    {
        string requested = Watts(targetW);
        if (RangeOf(_gpu.Info) is not { } r) return ApplyError.Fail(requested, OemTextKeys.TgpUnavailable, _gpu.LastError);
        if (targetW < r.BaseW || targetW > r.CeilingW) return OutOfRange(requested, r);
        return Write(requested, Plan(targetW, r.BaseW, r.CeilingW));
    }

    /// <summary>Sets exact values (profiles). Refused when the card's current ceiling does not allow them.</summary>
    public ApplyResult Apply(TgpSetting setting)
    {
        string requested = Text(setting);
        if (!setting.CtgpOn && setting.DynamicBoostW is >= 0 and <= UniwillOemPowerService.DbOffsetMaxW) return Write(requested, setting);
        if (RangeOf(_gpu.Info) is not { } r) return ApplyError.Fail(requested, OemTextKeys.TgpUnavailable, _gpu.LastError);
        if (setting.CtgpOffsetW < 0 || setting.CtgpOffsetW > r.CeilingW - r.BaseW
            || setting.DynamicBoostW is < 0 or > UniwillOemPowerService.DbOffsetMaxW)
            return OutOfRange(requested, r);
        return Write(requested, setting);
    }

    /// <summary>
    /// What the firmware has now, for a profile; null when it cannot be read or may not be written back (untested board
    /// not accepted).
    /// </summary>
    public TgpSetting? Read()
    {
        try
        {
            var d = _oem.Detect();
            if (d.Status != OemStatus.Available || !(d.BoardVerified || _acceptUnverifiedBoard())) return null;
            return SettingOf(_oem.ReadState()) is { } now ? Clamp(now, RangeOf(_gpu.Info)) : null;
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }   // unexpected WMI object
    }

    /// <summary>
    /// Writes a full firmware request (mode, cTGP, Boost) behind the same gate as every other GPU write. Switching cTGP
    /// on or changing its offset needs a known ceiling and must stay within it; asking for what the EC already has is
    /// fine, so the mode can always be changed.
    /// </summary>
    public OemApplyResult Apply(OemPowerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CtgpEnabled != false && (request.CtgpEnabled == true || request.CtgpOffsetW != null))
        {
            var range = RangeOf(_gpu.Info);
            bool allowed = range is { } r && request.CtgpOffsetW is null or >= 0 && !(request.CtgpOffsetW > r.CeilingW - r.BaseW);
            if (!allowed && !AlreadySet(request))
                return new OemApplyResult(false, null, range == null ? OemTextKeys.TgpUnavailable : OemTextKeys.TgpOutOfRange);
        }
        return Gated(request with { AcceptUnverifiedBoard = _acceptUnverifiedBoard() });
    }

    /// <summary>The EC, read now, already has the requested cTGP.</summary>
    bool AlreadySet(OemPowerRequest request)
    {
        try
        {
            return SettingOf(_oem.ReadState()) is { CtgpOn: true } now && (request.CtgpOffsetW ?? now.CtgpOffsetW) == now.CtgpOffsetW;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    OemApplyResult Gated(OemPowerRequest request)
    {
        if (_gate?.TryBeginWrite() == false) return new OemApplyResult(false, null, ServiceTextKeys.TunerBusy);
        try { return _oem.Apply(request); }
        catch (UnauthorizedAccessException) { return new OemApplyResult(false, null, OemTextKeys.AccessDenied); }
        finally { _gate?.EndWrite(); }
    }

    /// <summary>The setting in an EC snapshot, or null when one of its registers could not be read. Pure.</summary>
    public static TgpSetting? SettingOf(OemPowerState? s)
    {
        if (s is not { CtgpEnabled: bool on, CtgpOffsetW: int ctgp, DynamicBoostEnabled: bool boost, DynamicBoostOffsetW: int db }) return null;
        int boostW = boost ? db : 0;
        return on ? new TgpSetting(ctgp, boostW) : TgpSetting.Off(boostW);
    }

    /// <summary>The firmware power stored in a profile, or null when the profile leaves it alone. Pure.</summary>
    public static TgpSetting? SettingOf(Profile? p) => p switch
    {
        { OemCtgpEnabled: true, OemCtgpW: int ctgp } => new TgpSetting(ctgp, p.OemDynamicBoostW ?? 0),
        { OemCtgpEnabled: false } => TgpSetting.Off(p.OemDynamicBoostW ?? 0),
        _ => null,
    };

    /// <summary>
    /// The part of a setting the card can use: an offset above the ceiling (left by another tool, or by a ceiling that
    /// went down) does nothing extra and could not be applied again. Pure.
    /// </summary>
    public static TgpSetting Clamp(TgpSetting setting, (int BaseW, int CeilingW)? range) => setting with
    {
        CtgpOffsetW = range is { } r ? Math.Min(setting.CtgpOffsetW, r.CeilingW - r.BaseW) : setting.CtgpOffsetW,
        DynamicBoostW = Math.Min(setting.DynamicBoostW, UniwillOemPowerService.DbOffsetMaxW),
    };

    /// <summary>GPU power (W) a setting allows, never above the card's ceiling; null while cTGP is off. Pure.</summary>
    public static int? TotalOf(TgpSetting? setting, (int BaseW, int CeilingW)? range) =>
        setting is { CtgpOn: true } s && range is { } r ? Math.Min(r.BaseW + s.CtgpOffsetW + s.DynamicBoostW, r.CeilingW) : null;

    ApplyResult Write(string requested, TgpSetting setting)
    {
        try
        {
            var r = Gated(new OemPowerRequest
            {
                CtgpEnabled = setting.CtgpOn,
                CtgpOffsetW = setting.CtgpOn ? setting.CtgpOffsetW : null,
                DynamicBoostEnabled = setting.DynamicBoostW > 0,
                DynamicBoostOffsetW = setting.CtgpOn || setting.DynamicBoostW > 0 ? setting.DynamicBoostW : null,
                AcceptUnverifiedBoard = _acceptUnverifiedBoard(),
            });
            string readBack = SettingOf(r.ReadBack) is { } now ? Text(now) : "?";
            return r.Ok ? new ApplyResult(true, requested, readBack)
                : ApplyError.Fail(requested, r.ErrorKey ?? OemTextKeys.WriteFailed, readBack: readBack);
        }
        catch (InvalidOperationException e) { return ApplyError.Fail(requested, OemTextKeys.TgpUnavailable, e.Message); }
    }

    static ApplyResult OutOfRange(string requested, (int BaseW, int CeilingW) r) =>
        ApplyError.Fail(requested, OemTextKeys.TgpOutOfRange, string.Create(CultureInfo.InvariantCulture, $"{r.BaseW}..{r.CeilingW} W"));

    static string Watts(int w) => string.Create(CultureInfo.InvariantCulture, $"GPU {w} W");

    static string Text(TgpSetting s) => string.Create(CultureInfo.InvariantCulture,
        $"cTGP {(s.CtgpOn ? $"+{s.CtgpOffsetW} W" : "off")}; Boost +{s.DynamicBoostW} W");
}

/// <summary>Localizer keys of the firmware write path.</summary>
public static class OemTextKeys
{
    /// <summary>Not elevated.</summary>
    public const string AccessDenied = "oem.accessDenied";
    /// <summary>The firmware refused a write; the previous values were restored.</summary>
    public const string WriteFailed = "oem.ecWriteFailed";
    /// <summary>A value did not read back; the previous values were restored.</summary>
    public const string VerifyFailed = "oem.applyVerifyFailed";
    /// <summary>A write failed and the previous values could not be restored either.</summary>
    public const string RollbackFailed = "oem.rollbackFailed";
    /// <summary>Not a Uniwill design: there is nothing to accept, the firmware interface does not exist.</summary>
    public const string NotUniwill = "oem.status.notUniwill";
    /// <summary>The board was not tested and the user did not accept the risk.</summary>
    public const string BoardNotVerified = "oem.boardNotVerified";
    /// <summary>Firmware or card ceiling not available.</summary>
    public const string TgpUnavailable = "oem.tgp.unavailable";
    /// <summary>The target is above the ceiling the card reports (or below its base).</summary>
    public const string TgpOutOfRange = "oem.tgp.outOfRange";
}
