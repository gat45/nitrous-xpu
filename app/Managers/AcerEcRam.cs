using System;
using System.Threading;

namespace Nitrous.Managers;

/// <summary>
/// Direct Acer EC RAM access over the ACPI EC ports (0x66 command/status, 0x62 data) through
/// PawnIO's signed LpcACPIEC module.
///
/// Addresses and scaling come from the AN16S-61 reverse notes (EC RAM window 0xFE708500, so
/// 0xFE708500 + offset == ACPI EC offset):
///   0x86       power profile (0x0A Eco, 0x0B Balanced, 0x0E Performance, 0x05 Turbo)
///   0x14-0x15  PL1 (declared PL1H/PL1L in DSDT; 1/8 W big endian per notes, unverified)
///   0x16-0x17  PL2 (declared PL2H/PL2L in DSDT; 1/8 W big endian per notes, unverified)
///   0x58/0x59  CPU / GPU temperature CTMP / GTMP (deg C), 0x52 ambient ETP2 (DSDT)
///              0x19 is SMST (system state), not a temperature.
///   0xC0-0xC1  CPU fan RPM x4, 0xC2-0xC3 GPU fan RPM x4
///   0x6D       ACTP adapter power class (Quanta): 0x02 = 135 W, 0x07 = 180 W, 0x08 = 230 W.
///              0x06 must never be written (maps to 100 W in the charger table).
///
/// The exchange sequence is the one from the ACTPFix script: take the Access_EC mutex, poll the
/// input-buffer-full flag, use the burst read (0x82/0x83) with plain reads as fallback, write with
/// 0x81 + address + value. A write must always be verified by reading the register back.
/// </summary>
internal static class AcerEcRam
{
    public const byte ActpRegister = 0x6D;
    public const byte Actp90W = 0x01;
    public const byte Actp135W = 0x02;
    public const byte Actp180W = 0x07;
    public const byte Actp230W = 0x08;

    private const byte PortData = 0x62;
    private const byte PortStatus = 0x66;
    private const string MutexName = @"Global\Access_EC";

    private static readonly object Gate = new();

    private static byte ReadPort(byte port) =>
        PawnIo.ReadIoPort(port) ??
        throw new InvalidOperationException($"PawnIO: cannot read port 0x{port:X2} (PawnIO or LpcACPIEC missing).");

    private static void WritePort(byte port, byte value)
    {
        if (!PawnIo.WriteIoPort(port, value))
            throw new InvalidOperationException($"PawnIO: cannot write port 0x{port:X2} (PawnIO or LpcACPIEC missing).");
    }

    private static bool WaitIbfClear(int polls)
    {
        for (var i = 0; i < polls; i++)
            if ((ReadPort(PortStatus) & 0x02) == 0) return true;
        return false;
    }

    private static bool WaitObfSet(int polls)
    {
        for (var i = 0; i < polls; i++)
            if ((ReadPort(PortStatus) & 0x01) != 0) return true;
        return false;
    }

    private static Mutex OpenMutex() => new(false, MutexName);

    private static bool TryOwn(Mutex mutex, int timeoutMs)
    {
        try
        {
            return mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>Reads one EC RAM byte. Null when the controller never answers.</summary>
    public static byte? Read(byte address) => ReadStable(address);

    /// <summary>
    /// Reads an EC byte until the same value arrives twice in a row. The EC sometimes returns
    /// the previous transaction's byte (seen on 0x58/0x14: 0x90 instead of 0x32/0x2D), so a single
    /// read is not reliable enough for display or write verification.
    /// </summary>
    private static byte? ReadStable(byte address)
    {
        byte? previous = null;
        byte? last = null;
        for (var i = 0; i < 6; i++)
        {
            var value = ReadRaw(address);
            if (value is null) continue;
            last = value;
            if (previous == value) return value;
            previous = value;
        }
        return last;
    }

    private static byte? ReadRaw(byte address)
    {
        lock (Gate)
        {
            using var mutex = OpenMutex();
            var owned = TryOwn(mutex, 5000);
            if (!owned) throw new InvalidOperationException("The Global\\Access_EC mutex is busy (is RWEverything or another EC tool open?).");

            try
            {
                for (var attempt = 1; attempt <= 20; attempt++)
                {
                    var burst = (attempt % 2) == 1;
                    if ((ReadPort(PortStatus) & 0x01) != 0) ReadPort(PortData);

                    if (burst)
                    {
                        if (!WaitIbfClear(800)) continue;
                        WritePort(PortStatus, 0x82);
                        if (WaitObfSet(80)) ReadPort(PortData);
                    }

                    if (!WaitIbfClear(800))
                    {
                        if (burst) { WaitIbfClear(200); WritePort(PortStatus, 0x83); }
                        continue;
                    }
                    WritePort(PortStatus, 0x80);

                    if (!WaitIbfClear(800))
                    {
                        if (burst) { WaitIbfClear(200); WritePort(PortStatus, 0x83); }
                        continue;
                    }
                    WritePort(PortData, address);

                    if (WaitObfSet(1200))
                    {
                        var value = ReadPort(PortData);
                        if (burst) { WaitIbfClear(400); WritePort(PortStatus, 0x83); }
                        return value;
                    }

                    if (burst) { WaitIbfClear(400); WritePort(PortStatus, 0x83); }
                }

                return null;
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    /// <summary>Writes one EC RAM byte. Callers must read the register back to verify.</summary>
    public static void Write(byte address, byte value)
    {
        lock (Gate)
        {
            using var mutex = OpenMutex();
            var owned = TryOwn(mutex, 5000);
            if (!owned) throw new InvalidOperationException("The Global\\Access_EC mutex is busy (is RWEverything or another EC tool open?).");

            try
            {
                if ((ReadPort(PortStatus) & 0x01) != 0) ReadPort(PortData);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before 0x82.");
                WritePort(PortStatus, 0x82);
                if (WaitObfSet(80)) ReadPort(PortData);

                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before 0x81.");
                WritePort(PortStatus, 0x81);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before address.");
                WritePort(PortData, address);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before value.");
                WritePort(PortData, value);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout after value.");
                WritePort(PortStatus, 0x83);
                WaitIbfClear(400);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    /// <summary>PL1 in watts (EC 0x14-0x15, big endian, 1/8 W).</summary>
    public static double? Pl1Watts()
    {
        var hi = Read(0x14);
        var lo = Read(0x15);
        return hi is null || lo is null ? null : ((hi.Value << 8) | lo.Value) / 8.0;
    }

    /// <summary>PL2 in watts (EC 0x16-0x17, big endian, 1/8 W).</summary>
    public static double? Pl2Watts()
    {
        var hi = Read(0x16);
        var lo = Read(0x17);
        return hi is null || lo is null ? null : ((hi.Value << 8) | lo.Value) / 8.0;
    }

    /// <summary>Raw PL bytes, e.g. "2D55". The 1/8 W decoding is only plausible when the value is in 5-150 W.</summary>
    public static string? Pl1Raw() => Read(0x14) is { } hi && Read(0x15) is { } lo ? $"{hi:X2}{lo:X2}" : null;

    public static string? Pl2Raw() => Read(0x16) is { } hi && Read(0x17) is { } lo ? $"{hi:X2}{lo:X2}" : null;

    public static bool IsPlausiblePl(double? watts) => watts is >= 5 and <= 150;

    /// <summary>CPU temperature (CTMP 0x58), only when the value is a plausible deg C reading.</summary>
    public static int? CpuTemp() => PlausibleTemp(Read(0x58));

    /// <summary>GPU temperature (GTMP 0x59), only when plausible.</summary>
    public static int? GpuTemp() => PlausibleTemp(Read(0x59));

    /// <summary>Ambient temperature (ETP2 0x52), only when plausible.</summary>
    public static int? AmbientTemp() => PlausibleTemp(Read(0x52));

    private static int? PlausibleTemp(byte? value) => value is >= 5 and <= 115 ? value.Value : null;

    public static byte? Profile() => Read(0x86);

    public static byte? Actp() => Read(ActpRegister);

    /// <summary>PL1/PL2 EC presets from mem_boost.py (1/8 W, big endian: PL1H, PL1L, PL2H, PL2L).</summary>
    public static readonly (string Name, byte Pl1H, byte Pl1L, byte Pl2H, byte Pl2L)[] PowerPresets =
    {
        ("Stock (28W/65W)", 0x00, 0xE0, 0x02, 0x08),
        ("Boost (35W/70W)", 0x01, 0x18, 0x02, 0x38),
        ("Perf (45W/80W)", 0x01, 0x68, 0x02, 0x80),
        ("Max (54W/90W)", 0x01, 0xB0, 0x02, 0xD0)
    };

    /// <summary>Writes PL1/PL2 to EC 0x14-0x17 and verifies by reading both limits back.</summary>
    public static bool SetPowerLimits(byte pl1h, byte pl1l, byte pl2h, byte pl2l, out string message)
    {
        Write(0x14, pl1h);
        Write(0x15, pl1l);
        Write(0x16, pl2h);
        Write(0x17, pl2l);

        var wantPl1 = ((pl1h << 8) | pl1l) / 8.0;
        var wantPl2 = ((pl2h << 8) | pl2l) / 8.0;
        var gotPl1 = Pl1Watts();
        var gotPl2 = Pl2Watts();
        var ok = gotPl1 is not null && gotPl2 is not null &&
                 Math.Abs(gotPl1.Value - wantPl1) < 0.05 && Math.Abs(gotPl2.Value - wantPl2) < 0.05;
        message = ok
            ? $"PL1/PL2: {gotPl1:0.0} W / {gotPl2:0.0} W (EC 0x14-0x17)."
            : $"PL1/PL2 verify failed: read {gotPl1:0.0} W / {gotPl2:0.0} W, wanted {wantPl1:0.0} W / {wantPl2:0.0} W.";
        return ok;
    }

    /// <summary>Writes the power profile byte (EC 0x86) and verifies it by reading it back.</summary>
    public static bool SetProfile(byte profile, out string message)
    {
        Write(0x86, profile);
        Thread.Sleep(150);
        var got = Profile();
        if (got != profile)
        {
            // Some EC registers ignore the burst write; retry the direct 0x81 write.
            try { WriteSimple(0x86, profile); } catch { }
            Thread.Sleep(150);
            got = Profile();
        }
        var ok = got == profile;
        message = ok
            ? $"EC profile 0x86 = 0x{got:X2} ({ProfileName(got)})."
            : $"EC profile verify failed: read 0x{got:X2} ({ProfileName(got)}), wanted 0x{profile:X2}.";
        return ok;
    }

    /// <summary>Direct 0x81 + address + value write (no 0x82 burst wrapper). Some EC registers only accept this.</summary>
    private static void WriteSimple(byte address, byte value)
    {
        lock (Gate)
        {
            using var mutex = OpenMutex();
            var owned = TryOwn(mutex, 5000);
            if (!owned) throw new InvalidOperationException("The Global\\Access_EC mutex is busy (is RWEverything or another EC tool open?).");

            try
            {
                if ((ReadPort(PortStatus) & 0x01) != 0) ReadPort(PortData);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before 0x81.");
                WritePort(PortStatus, 0x81);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before address.");
                WritePort(PortData, address);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout before value.");
                WritePort(PortData, value);
                if (!WaitIbfClear(800)) throw new InvalidOperationException("EC: IBF timeout after value.");
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    /// <summary>Writes ACTP (0x6D) and retries (burst write, then direct 0x81 write) while the EC still reports the old value.</summary>
    public static bool SetActp(byte target, out byte? readback, out int attempts, int maxAttempts = 10)
    {
        byte? last = null;
        for (attempts = 1; attempts <= maxAttempts; attempts++)
        {
            try { Write(ActpRegister, target); } catch { }
            Thread.Sleep(150);
            last = Read(ActpRegister);
            if (last == target)
            {
                readback = last;
                return true;
            }

            try { WriteSimple(ActpRegister, target); } catch { }
            Thread.Sleep(150);
            last = Read(ActpRegister);
            if (last == target)
            {
                readback = last;
                return true;
            }
            Thread.Sleep(200);
        }
        readback = last ?? Actp();
        return readback == target;
    }

    public static int? CpuFanRpm()
    {
        var lo = Read(0xC0);
        var hi = Read(0xC1);
        return lo is null || hi is null ? null : ((hi.Value << 8) | lo.Value) * 4;
    }

    public static int? GpuFanRpm()
    {
        var lo = Read(0xC2);
        var hi = Read(0xC3);
        return lo is null || hi is null ? null : ((hi.Value << 8) | lo.Value) * 4;
    }

    public static string ProfileName(byte? value) => value switch
    {
        0x0A => "Eco",
        0x0B => "Balanced",
        0x0E => "Performance",
        0x05 => "Turbo",
        null => "?",
        _ => $"0x{value:X2}"
    };

    public static string ActpName(byte? value) => value switch
    {
        Actp90W => "90 W",
        Actp135W => "135 W (stock)",
        Actp180W => "180 W",
        Actp230W => "230 W",
        0x04 => "45 W",
        0x06 => "100 W (do not write)",
        0x00 => "65 W",
        null => "?",
        _ => $"0x{value:X2}"
    };
}
