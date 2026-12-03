using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SpinnyDisc.Core.Interop;

namespace SpinnyDisc.Core.Devices;

public sealed record SmartSnapshot
{
    public bool Available { get; init; }
    public string Transport { get; init; } = "none";   // NVMe | ATA | SAT-USB | none
    public string RawHex { get; init; } = "";
    public Dictionary<string, string> Fields { get; init; } = new();
    public List<string> Attempts { get; init; } = new();
    public string? Failure { get; init; }
}

public static class SmartReader
{
    /// <summary>Try every SMART path that makes sense for this bus. Never throws.</summary>
    public static SmartSnapshot Capture(DiskDescriptor disk, SafeFileHandle? h)
    {
        var attempts = new List<string>();
        try
        {
            // The engine's handle is read-only + FILE_FLAG_OVERLAPPED. Nearly every
            // SMART ioctl needs R+W access (ATA_PT_EX, SMART_RCV_DRIVE_DATA,
            // STORAGE_PROTOCOL_COMMAND), and a null-overlapped DeviceIoControl on an
            // overlapped handle is a documented grey area — open our own sync handle.
            using var own = OpenQueryHandle(disk.Path);
            SafeFileHandle? q = own ?? h;
            if (own is null)
                attempts.Add("query handle: CreateFile r+w failed — using engine handle (read-only, overlapped)");
            if (q is null)
                return new SmartSnapshot { Available = false, Failure = "no usable handle", Attempts = attempts };

            // NVMe log page 0x02 — works on real NVMe and on bridges that pass
            // STORAGE_PROPERTY_QUERY protocol queries through.
            if (disk.BusType is StorageBusType.Nvme or StorageBusType.Usb)
            {
                if (TryNvmeHealth(q, attempts) is { } nvme)
                    return nvme with { Attempts = attempts };
                // Raw NVMe admin command path (stornvme; needs R+W).
                if (TryNvmeProtocolCommand(q, attempts) is { } nvme3)
                    return nvme3 with { Attempts = attempts };
            }

            if (disk.BusType is StorageBusType.Sata or StorageBusType.Ata
                or StorageBusType.Raid or StorageBusType.Sas)
                if (TryAtaSmart(q, attempts) is { } ata)
                    return ata with { Transport = "ATA", Attempts = attempts };

            // USB: SAT ATA pass-through (many SATA bridges support it), plus
            // the Realtek NVMe tunnel for RTL9210-class bridges.
            if (disk.BusType == StorageBusType.Usb)
            {
                if (disk.UsbVidPid?.Contains("0BDA", StringComparison.OrdinalIgnoreCase) == true
                    && TryRtl9210Smart(q, attempts) is { } rtl)
                    return rtl with { Attempts = attempts };
                if (TryAtaSmart(q, attempts) is { } sat)
                    return sat with { Transport = "SAT-USB", Attempts = attempts };
                if (TryLegacySmart(q, attempts) is { } legacy)
                    return legacy with { Transport = "SAT-USB(legacy)", Attempts = attempts };
            }

            // Last resort for anything else.
            if (TryAtaSmart(q, attempts) is { } any)
                return any with { Transport = "ATA", Attempts = attempts };
            if (TryLegacySmart(q, attempts) is { } leg)
                return leg with { Transport = "legacy", Attempts = attempts };

            return new SmartSnapshot { Available = false, Failure = "no transport succeeded", Attempts = attempts };
        }
        catch (Exception ex)
        {
            return new SmartSnapshot { Available = false, Failure = ex.Message, Attempts = attempts };
        }
    }

    /// <summary>Synchronous GENERIC_READ|GENERIC_WRITE handle for ioctls. Null on failure.</summary>
    public static SafeFileHandle? OpenQueryHandle(string path)
    {
        var h = Kernel32.CreateFile(path,
            Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE,
            Kernel32.FILE_SHARE_READ | Kernel32.FILE_SHARE_WRITE,
            IntPtr.Zero, Kernel32.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    // ---------------- NVMe ----------------

    private static SmartSnapshot? TryNvmeHealth(SafeFileHandle h, List<string> log)
    {
        // SMART/health (lid 0x02) is a controller-scope log page — the adapter
        // property is the documented target; some stacks also accept the
        // device/namespace query, so try both.
        return TryNvmeHealthProperty(h, Ioctl.StorageAdapterProtocolSpecificProperty, "nvme-prop49", log)
            ?? TryNvmeHealthProperty(h, Ioctl.StorageDeviceProtocolSpecificProperty, "nvme-prop50", log);
    }

    private static unsafe SmartSnapshot? TryNvmeHealthProperty(SafeFileHandle h, int propertyId, string tag, List<string> log)
    {
        // One buffer holds query + spec + the protocol-data area — stornvme
        // requires the data region to exist in the input buffer.
        int specLen = Marshal.SizeOf<StorageProtocolSpecificData>();      // 40
        var io = new byte[8 + specLen + 512];
        BitConverter.GetBytes(propertyId).CopyTo(io, 0);
        BitConverter.GetBytes(Ioctl.PropertyStandardQuery).CopyTo(io, 4);
        var spec = new StorageProtocolSpecificData
        {
            ProtocolType = Ioctl.ProtocolTypeNvme,
            DataType = Ioctl.NVMeDataTypeLogPage,
            ProtocolDataRequestValue = Ioctl.NVMeLogPageSmartHealth,
            ProtocolDataRequestSubValue = 0,                 // log page offset, low 32 bits
            ProtocolDataOffset = (uint)specLen,              // data area, relative to spec start
            ProtocolDataLength = 512,
            ProtocolDataRequestSubValue2 = 0,                // log page offset, high 32 bits
            ProtocolDataRequestSubValue3 = 0,                // log specific identifier
            ProtocolDataRequestSubValue4 = 0,                // STORAGE_PROTOCOL_DATA_SUBVALUE_GET_LOG_PAGE
        };
        MemoryMarshal.Write(io.AsSpan(8), in spec);

        if (!DiskIoctl.Send(h, Ioctl.IOCTL_STORAGE_QUERY_PROPERTY, io, io, out int ret, out int err))
        {
            log.Add($"{tag}: DeviceIoControl failed win32={err}");
            return null;
        }
        if (ret < 48)
        {
            log.Add($"{tag}: short response ret={ret}");
            return null;
        }

        // Out: STORAGE_PROTOCOL_DATA_DESCRIPTOR = Version+Size+SpecData(40)+data.
        // ProtocolDataOffset is relative to the spec block (echoed at +8).
        int off = (int)BitConverter.ToUInt32(io, 8 + 16);
        int len = (int)BitConverter.ToUInt32(io, 8 + 20);
        int abs = 8 + off;
        if (off <= 0 || len < 512 || abs + 512 > ret)
        {
            log.Add($"{tag}: bad descriptor ret={ret} dataOff={off} dataLen={len}");
            return null;
        }
        return NvmeHealthSnapshot(io.AsSpan(abs, 512), "NVMe");
    }

    // ---------------- NVMe-over-SCSI vendor tunnels (USB bridges) ----------------

    /// <summary>
    /// Realtek RTL9210 NVMe tunnel: SCSI CDB 0xE4 wraps an NVMe admin command
    /// (as implemented by smartmontools -d sntrealtek). The bridge only
    /// supports Identify + Get Log Page; log reads cap at 0x200 bytes.
    /// </summary>
    private static SmartSnapshot? TryRtl9210Smart(SafeFileHandle h, List<string> log)
    {
        const string tag = "rtl9210";
        // Get Log Page (opcode 0x02), lid=0x02 in cdw10 low byte, 512 bytes.
        var raw = ScsiPassThrough(h, nvmeOpcode: 0x02, cdw10: 0x02, dataLen: 512, log, tag);
        return raw is null ? null : NvmeHealthSnapshot(raw, "NVMe-RTL9210");
    }

    /// <summary>SCSI_PASS_THROUGH with the Realtek NVMe tunnel CDB.</summary>
    private static unsafe byte[]? ScsiPassThrough(SafeFileHandle h, byte nvmeOpcode,
        uint cdw10, uint dataLen, List<string> log, string tag)
    {
        int sptLen = Marshal.SizeOf<ScsiPassThrough>();
        var io = new byte[sptLen + (int)dataLen];
        ref var s = ref MemoryMarshal.AsRef<ScsiPassThrough>(io.AsSpan());
        s.Length = (ushort)sptLen;
        s.CdbLength = 16;
        s.DataIn = Ioctl.SCSI_IOCTL_DATA_IN;
        s.DataTransferLength = dataLen;
        s.TimeOutValue = 20;
        s.DataBufferOffset = (nuint)sptLen;
        // CDB 0xE4: [0]=0xE4 [1..2]=data length LE [3]=NVMe opcode [4]=cdw10 low byte
        s.Cdb[0] = 0xE4;
        s.Cdb[1] = (byte)dataLen;
        s.Cdb[2] = (byte)(dataLen >> 8);
        s.Cdb[3] = nvmeOpcode;
        s.Cdb[4] = (byte)cdw10;

        var outBuf = new byte[io.Length];
        if (!DiskIoctl.Send(h, Ioctl.IOCTL_SCSI_PASS_THROUGH, io, outBuf, out int ret, out int err))
        {
            log.Add($"{tag}: DeviceIoControl failed win32={err}");
            return null;
        }
        var r = MemoryMarshal.Read<ScsiPassThrough>(outBuf);
        if (r.ScsiStatus != 0 || ret < sptLen + (int)Math.Min(dataLen, 1u))
        {
            log.Add($"{tag}: scsi status={r.ScsiStatus} ret={ret}");
            return null;
        }
        return outBuf[sptLen..(sptLen + (int)dataLen)];
    }

    /// <summary>Get Log Page via IOCTL_STORAGE_PROTOCOL_COMMAND — needs R+W, stornvme only.</summary>
    private static unsafe SmartSnapshot? TryNvmeProtocolCommand(SafeFileHandle h, List<string> log)
    {
        const string tag = "nvme-cmd";
        const uint CmdLen = Ioctl.STORAGE_PROTOCOL_COMMAND_LENGTH_NVME;   // 64
        const uint DataLen = 512;
        int hdr = Ioctl.StorageProtocolCommandSize;                       // 80
        var io = new byte[hdr + (int)(CmdLen + DataLen)];
        var cmd = new StorageProtocolCommand
        {
            Version = Ioctl.STORAGE_PROTOCOL_STRUCTURE_VERSION,
            Length = (uint)hdr,
            ProtocolType = Ioctl.ProtocolTypeNvme,
            Flags = Ioctl.STORAGE_PROTOCOL_COMMAND_FLAG_ADAPTER_REQUEST,
            CommandLength = CmdLen,
            DataFromDeviceTransferLength = DataLen,
            TimeOutValue = 10,
            DataFromDeviceBufferOffset = (uint)(hdr + CmdLen),
            CommandSpecific = Ioctl.STORAGE_PROTOCOL_SPECIFIC_NVME_ADMIN_COMMAND,
        };
        MemoryMarshal.Write(io.AsSpan(), in cmd);

        // 64-byte NVMe admin command: Get Log Page, SMART/health (lid 0x02), 512B.
        io[hdr] = 0x02;                                              // CDW0 opcode
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(io, hdr + 4);      // NSID = broadcast
        BitConverter.GetBytes(0x007F0002u).CopyTo(io, hdr + 40);     // CDW10: NUMDL=127 | LID=2

        if (!DiskIoctl.Send(h, Ioctl.IOCTL_STORAGE_PROTOCOL_COMMAND, io, io, out int ret, out int err))
        {
            log.Add($"{tag}: DeviceIoControl failed win32={err}");
            return null;
        }
        var r = MemoryMarshal.Read<StorageProtocolCommand>(io);
        if (r.ReturnStatus != Ioctl.STORAGE_PROTOCOL_STATUS_SUCCESS || r.ErrorCode != 0)
        {
            log.Add($"{tag}: ReturnStatus={r.ReturnStatus} ErrorCode={r.ErrorCode} ret={ret}");
            return null;
        }
        int off = (int)r.DataFromDeviceBufferOffset;
        if (off <= 0 || off + 512 > io.Length)
        {
            log.Add($"{tag}: bad data offset={off} ret={ret}");
            return null;
        }
        return NvmeHealthSnapshot(io.AsSpan(off, 512), "NVMe");
    }

    private static SmartSnapshot NvmeHealthSnapshot(ReadOnlySpan<byte> log, string transport)
    {
        var fields = new Dictionary<string, string>
        {
            ["CriticalWarning"] = $"0x{log[0]:X2}",
            ["TemperatureC"] = $"{BitConverter.ToUInt16(log[1..]) - 273}",
            ["AvailableSparePct"] = $"{log[3]}",
            ["SpareThresholdPct"] = $"{log[4]}",
            ["PercentageUsed"] = $"{log[5]}",
            ["DataUnitsRead"] = $"{Read128(log, 32)}",
            ["DataUnitsWritten"] = $"{Read128(log, 48)}",
            ["PowerCycles"] = $"{Read128(log, 112)}",
            ["PowerOnHours"] = $"{Read128(log, 128)}",
            ["UnsafeShutdowns"] = $"{Read128(log, 144)}",
            ["MediaErrors"] = $"{Read128(log, 160)}",
            ["ErrorLogEntries"] = $"{Read128(log, 176)}",
        };
        return new SmartSnapshot
        {
            Available = true,
            Transport = transport,
            RawHex = Convert.ToHexString(log),
            Fields = fields,
        };
    }

    private static UInt128 Read128(ReadOnlySpan<byte> s, int off) =>
        new(BitConverter.ToUInt64(s.Slice(off + 8, 8)), BitConverter.ToUInt64(s.Slice(off, 8)));

    // ---------------- ATA SMART via ATA_PASS_THROUGH_EX (direct or SAT) ----------------

    private static unsafe SmartSnapshot? TryAtaSmart(SafeFileHandle h, List<string> log)
    {
        const string tag = "ata-pt";
        var raw = AtaPassThrough(h, feature: Ioctl.SMART_READ_ATTRIBUTES, command: Ioctl.ATA_CMD_SMART, dataLen: 512, log, tag);
        if (raw is null)
        {
            // SMART may be disabled — try enabling, then re-read.
            if (AtaPassThrough(h, Ioctl.SMART_ENABLE_OPERATIONS, Ioctl.ATA_CMD_SMART, 0, log, tag) is not null)
                raw = AtaPassThrough(h, Ioctl.SMART_READ_ATTRIBUTES, Ioctl.ATA_CMD_SMART, 512, log, tag);
        }
        if (raw is null) return null;

        var fields = ParseAtaAttributes(raw);
        if (fields.Count == 0)
        {
            log.Add($"{tag}: 512B returned but no attributes parsed (bridge garbage?)");
            return null;
        }
        return new SmartSnapshot
        {
            Available = true,
            RawHex = Convert.ToHexString(raw),
            Fields = fields,
        };
    }

    /// <summary>IDENTIFY DEVICE (0xEC) — model/serial straight from the drive, behind lying bridges.</summary>
    public static unsafe (string model, string serial, string firmware)? TryIdentify(SafeFileHandle h)
    {
        var raw = AtaPassThrough(h, feature: 0, command: Ioctl.ATA_CMD_IDENTIFY_DEVICE, dataLen: 512,
            lbaMid: 0, lbaHigh: 0);
        if (raw is null || raw.Length < 512) return null;
        string serial = ReadSwappedAscii(raw, 20, 20);
        string firmware = ReadSwappedAscii(raw, 46, 8);
        string model = ReadSwappedAscii(raw, 54, 40);
        return string.IsNullOrWhiteSpace(model) ? null : (model, serial, firmware);
    }

    /// <summary>ATA DEVICE RESET (0x08) — best-effort, mostly a no-op on AHCI/SAT.</summary>
    public static unsafe bool TryAtaDeviceReset(SafeFileHandle h)
        => AtaPassThrough(h, feature: 0, command: Ioctl.ATA_CMD_DEVICE_RESET, dataLen: 0,
            lbaMid: 0, lbaHigh: 0) is not null;

    /// <summary>CHECK POWER MODE (0xE5) — cheap liveness probe.</summary>
    public static unsafe byte? CheckPowerMode(SafeFileHandle h)
    {
        var raw = AtaPassThrough(h, feature: 0, command: Ioctl.ATA_CMD_CHECK_POWER_MODE, dataLen: 0,
            lbaMid: 0, lbaHigh: 0);
        // Sector-count register = CurrentTaskFile[1] = struct offset 36+1.
        return raw is { Length: > 37 } ? raw[37] : null;
    }

    private static unsafe byte[]? AtaPassThrough(SafeFileHandle h, byte feature, byte command,
        uint dataLen, List<string>? log = null, string? tag = null,
        byte lbaMid = Ioctl.SMART_CYL_LOW, byte lbaHigh = Ioctl.SMART_CYL_HIGH,
        byte sectorCount = 1, byte device = 0xA0)
    {
        int bufLen = Ioctl.AtaPassThroughExSize + (int)Math.Max(dataLen, 1);
        var io = new byte[bufLen];
        ref var ap = ref MemoryMarshal.AsRef<AtaPassThroughEx>(io.AsSpan());
        ap.Length = (ushort)Ioctl.AtaPassThroughExSize;
        ap.AtaFlags = dataLen > 0 ? Ioctl.ATA_FLAGS_DATA_IN : (ushort)0;
        ap.DataTransferLength = dataLen;
        ap.TimeOutValue = 20;
        ap.DataBufferOffset = (nuint)Ioctl.AtaPassThroughExSize;
        ap.CurrentTaskFile[0] = feature;
        ap.CurrentTaskFile[1] = sectorCount;
        ap.CurrentTaskFile[3] = lbaMid;
        ap.CurrentTaskFile[4] = lbaHigh;
        ap.CurrentTaskFile[5] = device;
        ap.CurrentTaskFile[6] = command;

        var outBuf = new byte[bufLen];
        if (!DiskIoctl.Send(h, Ioctl.IOCTL_ATA_PASS_THROUGH_EX, io, outBuf, out int ret, out int err))
        {
            if (log is not null && (log.Count == 0 || !log[^1].StartsWith($"{tag}:")))
                log.Add($"{tag}: DeviceIoControl failed win32={err}");
            return null;
        }
        if (ret < Ioctl.AtaPassThroughExSize)
        {
            log?.Add($"{tag}: short response ret={ret}");
            return null;
        }
        return dataLen > 0 ? outBuf[Ioctl.AtaPassThroughExSize..(Ioctl.AtaPassThroughExSize + (int)dataLen)] : outBuf;
    }

    private static string ReadSwappedAscii(byte[] raw, int off, int len)
    {
        var sb = new StringBuilder(len);
        for (int i = 0; i < len; i += 2)
        {
            if (i + 1 < len) { sb.Append((char)raw[off + i + 1]); sb.Append((char)raw[off + i]); }
        }
        return sb.ToString().Trim('\0', ' ');
    }

    private static Dictionary<string, string> ParseAtaAttributes(byte[] page)
    {
        var fields = new Dictionary<string, string>();
        // 512-byte page: 30 attribute entries of 12 bytes starting at offset 2.
        for (int i = 0; i < 30; i++)
        {
            int off = 2 + i * 12;
            byte id = page[off];
            if (id == 0) continue;
            byte cur = page[off + 3], worst = page[off + 4];
            long rawVal = BitConverter.ToInt64(new byte[] {
                page[off + 5], page[off + 6], page[off + 7], page[off + 8],
                page[off + 9], page[off + 10], 0, 0 });
            string name = AttrName(id);
            fields[$"{id:D3}_{name}"] = $"norm={cur} worst={worst} raw={rawVal}";
        }
        return fields;
    }

    private static string AttrName(byte id) => id switch
    {
        5 => "ReallocatedSectors", 9 => "PowerOnHours", 12 => "PowerCycles",
        171 => "ProgramFailCount", 172 => "EraseFailCount", 173 => "WearLeveling",
        174 => "UnexpectedPowerLoss", 177 => "WearRangeDelta", 181 => "ProgramFailTotal",
        182 => "EraseFailTotal", 187 => "ReportedUncorrect", 188 => "CommandTimeout",
        190 => "AirflowTemp", 194 => "Temperature", 195 => "HardwareEccRecovered",
        196 => "ReallocEvents", 197 => "PendingSectors", 198 => "OfflineUncorrectable",
        199 => "UdmaCrcErrors", 231 => "SsdLifeLeft", 233 => "MediaWearout",
        241 => "TotalLbasWritten", 242 => "TotalLbasRead",
        _ => $"Attr{id}",
    };

    // ---------------- Legacy SMART_RCV_DRIVE_DATA ----------------

    private static unsafe SmartSnapshot? TryLegacySmart(SafeFileHandle h, List<string> log)
    {
        const string tag = "smart-rcv";
        var input = new byte[Marshal.SizeOf<SendCmdInParams>()];
        ref var sc = ref MemoryMarshal.AsRef<SendCmdInParams>(input.AsSpan());
        sc.cBufferSize = 512;
        sc.irDriveRegs.Features = Ioctl.SMART_READ_ATTRIBUTES;
        sc.irDriveRegs.SectorCount = 1;
        sc.irDriveRegs.CylLow = Ioctl.SMART_CYL_LOW;
        sc.irDriveRegs.CylHigh = Ioctl.SMART_CYL_HIGH;
        sc.irDriveRegs.Command = Ioctl.ATA_CMD_SMART;

        var output = new byte[Marshal.SizeOf<SendCmdInParams>() + 16 + 512];
        if (!DiskIoctl.Send(h, Ioctl.SMART_RCV_DRIVE_DATA, input, output, out int ret, out int err))
        {
            log.Add($"{tag}: DeviceIoControl failed win32={err}");
            return null;
        }
        if (ret < output.Length - 512)
        {
            log.Add($"{tag}: short response ret={ret}");
            return null;
        }

        // SENDCMDOUTPARAMS: cBufferSize(4) + DRIVERSTATUS(8: bDriverError,bIDEStatus,res[2],dwReserved[2]) then data
        var raw = output[^512..];
        var fields = ParseAtaAttributes(raw);
        if (fields.Count == 0)
        {
            log.Add($"{tag}: 512B returned but no attributes parsed");
            return null;
        }
        return new SmartSnapshot { Available = true, RawHex = Convert.ToHexString(raw), Fields = fields };
    }
}
