// Generic reader for a HID Power Device (UPS). Discovers every value and status
// bit the device declares, names them with NUT-style paths
// (e.g. "UPS.PowerSummary.RemainingCapacity") and reads them via feature/input reports.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UpsMonitor
{
    internal sealed class HidField
    {
        public int ReportType;        // HidNative.ReportInput / ReportFeature
        public byte ReportId;
        public ushort UsagePage;
        public ushort Usage;
        public ushort LinkCollection;
        public string Path;
        public bool IsButton;
        public int BitSize;
        public int ReportCount;
        public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
        public int UnitExp;           // decimal exponent, already sign-decoded
        public uint Units;            // raw HID unit code

        // HID units are CGS-based (g, cm): Volt/Watt/VA come out as 10^7 of the SI unit.
        // Any unit with length^2 * mass (energy-derived) gets its exponent shifted by -7.
        public int EffectiveExp
        {
            get
            {
                int length = Nibble(1), mass = Nibble(2);
                return (length == 2 && mass == 1) ? UnitExp - 7 : UnitExp;
            }
        }

        public string UnitLabel
        {
            get
            {
                switch (Units)
                {
                    case 0xF0D121: return "V";
                    case 0xD121: return Usage == 0x33 || Usage == 0x43 ? "VA" : "W";
                    case 0x100001: return "A";
                    case 0xF001: return "Hz";
                    case 0x1001: return "s";
                    case 0x10001: return "K";
                    default: return "";
                }
            }
        }

        private int Nibble(int i)
        {
            int n = (int)((Units >> (i * 4)) & 0xF);
            return n > 7 ? n - 16 : n;
        }

        public string TypeName
        {
            get { return ReportType == HidNative.ReportFeature ? "F" : (ReportType == HidNative.ReportInput ? "I" : "O"); }
        }

        public bool IsStringIndex
        {
            get
            {
                string name = UsageNames.Get(UsagePage, Usage);
                return !IsButton && name.Length > 1 && name[0] == 'i' && char.IsUpper(name[1]);
            }
        }
    }

    internal sealed class UpsReading
    {
        public HidField Field;
        public bool Ok;
        public long Raw;
        public double Value;
        public string Text;           // for string-index usages
#pragma warning disable 649   // only assigned in UpsMonitor.exe (readings received from the service)
        public string Display;        // preformatted value
#pragma warning restore 649

        public override string ToString()
        {
            if (Display != null) return Display;
            if (!Ok) return "(unreadable)";
            if (Text != null) return Text;
            string unit = Field.UnitLabel;
            return Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                   + (unit.Length > 0 ? " " + unit : "");
        }
    }

    internal sealed class UpsDevice : IDisposable
    {
        public const ushort EatonVendorId = 0x0463;

        private readonly SafeFileHandle _handle;
        private IntPtr _preparsed;
        private HidNative.HIDP_CAPS _caps;
        private readonly List<HidField> _fields = new List<HidField>();
        private string[] _collectionPaths;

        public string DevicePath { get; private set; }
        public ushort VendorId { get; private set; }
        public ushort ProductId { get; private set; }
        public string Manufacturer { get; private set; }
        public string Product { get; private set; }
        public string SerialNumber { get; private set; }
        public IList<HidField> Fields { get { return _fields; } }

        // ---------------------------------------------------------------- discovery

        public static List<string> FindDevicePaths(ushort vendorId)
        {
            var result = new List<string>();
            Guid hidGuid;
            HidNative.HidD_GetHidGuid(out hidGuid);

            uint len;
            if (HidNative.CM_Get_Device_Interface_List_SizeW(out len, ref hidGuid, null,
                    HidNative.CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != HidNative.CR_SUCCESS || len <= 1)
                return result;

            var buf = new char[len];
            if (HidNative.CM_Get_Device_Interface_ListW(ref hidGuid, null, buf, len,
                    HidNative.CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != HidNative.CR_SUCCESS)
                return result;

            foreach (string path in new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // Device paths look like \\?\HID#VID_0463&PID_FFFF#...
                if (path.IndexOf(string.Format("VID_{0:X4}", vendorId), StringComparison.OrdinalIgnoreCase) >= 0)
                    result.Add(path);
            }
            return result;
        }

        /// <summary>Opens the first Eaton UPS found, or returns null.</summary>
        public static UpsDevice OpenFirst()
        {
            foreach (string path in FindDevicePaths(EatonVendorId))
            {
                try
                {
                    var dev = new UpsDevice(path);
                    if (dev._caps.UsagePage == 0x84 || dev._caps.UsagePage == 0x85 || dev._fields.Count > 0)
                        return dev;
                    dev.Dispose();
                }
                catch (Exception)
                {
                    // try next interface
                }
            }
            return null;
        }

        public UpsDevice(string devicePath)
        {
            DevicePath = devicePath;
            _handle = OpenHandle(devicePath);
            if (_handle == null) throw new InvalidOperationException("Cannot open " + devicePath);

            var attr = new HidNative.HIDD_ATTRIBUTES();
            attr.Size = Marshal.SizeOf(typeof(HidNative.HIDD_ATTRIBUTES));
            if (HidNative.HidD_GetAttributes(_handle, ref attr))
            {
                VendorId = attr.VendorID;
                ProductId = attr.ProductID;
            }

            Manufacturer = ReadString(HidNative.HidD_GetManufacturerString);
            Product = ReadString(HidNative.HidD_GetProductString);
            SerialNumber = ReadString(HidNative.HidD_GetSerialNumberString);

            if (!HidNative.HidD_GetPreparsedData(_handle, out _preparsed))
                throw new InvalidOperationException("HidD_GetPreparsedData failed");
            if (HidNative.HidP_GetCaps(_preparsed, out _caps) != HidNative.HIDP_STATUS_SUCCESS)
                throw new InvalidOperationException("HidP_GetCaps failed");

            BuildCollectionPaths();
            LoadFields(HidNative.ReportFeature, _caps.NumberFeatureValueCaps, _caps.NumberFeatureButtonCaps);
            LoadFields(HidNative.ReportInput, _caps.NumberInputValueCaps, _caps.NumberInputButtonCaps);
        }

        private static SafeFileHandle OpenHandle(string path)
        {
            uint[] accessModes =
            {
                HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
                HidNative.GENERIC_READ,
                0
            };
            foreach (uint access in accessModes)
            {
                SafeFileHandle h = HidNative.CreateFileW(path, access,
                    HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero,
                    HidNative.OPEN_EXISTING, 0, IntPtr.Zero);
                if (!h.IsInvalid) return h;
                h.Dispose();
            }
            return null;
        }

        private delegate bool StringGetter(SafeFileHandle h, byte[] buffer, int length);

        private string ReadString(StringGetter getter)
        {
            var buf = new byte[512];
            if (!getter(_handle, buf, buf.Length)) return null;
            return DecodeWide(buf);
        }

        public string ReadIndexedString(int index)
        {
            if (index <= 0) return null;
            var buf = new byte[512];
            if (!HidNative.HidD_GetIndexedString(_handle, index, buf, buf.Length)) return null;
            return DecodeWide(buf);
        }

        private static string DecodeWide(byte[] buf)
        {
            string s = Encoding.Unicode.GetString(buf);
            int z = s.IndexOf('\0');
            return (z >= 0 ? s.Substring(0, z) : s).Trim();
        }

        // ------------------------------------------------------- collection paths

        private void BuildCollectionPaths()
        {
            uint count = _caps.NumberLinkCollectionNodes;
            int ptr = IntPtr.Size;
            int nodeSize = 16 + ptr;                     // 8 USHORTs-worth + ULONG bitfield + PVOID
            if (nodeSize % ptr != 0) nodeSize += ptr - nodeSize % ptr;

            var raw = new byte[count * nodeSize];
            if (count == 0 || HidNative.HidP_GetLinkCollectionNodes(raw, ref count, _preparsed) != HidNative.HIDP_STATUS_SUCCESS)
            {
                _collectionPaths = new string[0];
                return;
            }

            var usage = new ushort[count];
            var page = new ushort[count];
            var parent = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                int o = i * nodeSize;
                usage[i] = BitConverter.ToUInt16(raw, o);
                page[i] = BitConverter.ToUInt16(raw, o + 2);
                parent[i] = BitConverter.ToUInt16(raw, o + 4);
            }

            // Index duplicate siblings NUT-style: Input[1], Input[2] ...
            var names = new string[count];
            for (int i = 0; i < count; i++)
            {
                string name = UsageNames.Get(page[i], usage[i]);
                if (i > 0)
                {
                    int total = 0, mine = 0;
                    for (int j = 1; j < count; j++)
                    {
                        if (parent[j] == parent[i] && usage[j] == usage[i] && page[j] == page[i])
                        {
                            total++;
                            if (j <= i) mine = total;
                        }
                    }
                    if (total > 1) name += "[" + mine + "]";
                }
                names[i] = name;
            }

            _collectionPaths = new string[count];
            for (int i = 0; i < count; i++)
            {
                string path = names[i];
                int p = i;
                int guard = 0;
                while (p != 0 && guard++ < 64)
                {
                    p = parent[p];
                    path = names[p] + "." + path;
                }
                _collectionPaths[i] = path;
            }
        }

        private string CollectionPath(ushort link)
        {
            return link < _collectionPaths.Length ? _collectionPaths[link] : "Collection" + link;
        }

        // ------------------------------------------------------------- field list

        private void LoadFields(int reportType, ushort valueCapCount, ushort buttonCapCount)
        {
            if (valueCapCount > 0)
            {
                var raw = new byte[valueCapCount * HidNative.CapsStructSize];
                ushort n = valueCapCount;
                if (HidNative.HidP_GetValueCaps(reportType, raw, ref n, _preparsed) == HidNative.HIDP_STATUS_SUCCESS)
                {
                    for (int i = 0; i < n; i++)
                        AddCaps(raw, i * HidNative.CapsStructSize, reportType, false);
                }
            }
            if (buttonCapCount > 0)
            {
                var raw = new byte[buttonCapCount * HidNative.CapsStructSize];
                ushort n = buttonCapCount;
                if (HidNative.HidP_GetButtonCaps(reportType, raw, ref n, _preparsed) == HidNative.HIDP_STATUS_SUCCESS)
                {
                    for (int i = 0; i < n; i++)
                        AddCaps(raw, i * HidNative.CapsStructSize, reportType, true);
                }
            }
        }

        private void AddCaps(byte[] raw, int o, int reportType, bool isButton)
        {
            ushort usagePage = BitConverter.ToUInt16(raw, o + 0);
            byte reportId = raw[o + 2];
            ushort link = BitConverter.ToUInt16(raw, o + 6);
            bool isRange = raw[o + 12] != 0;
            ushort usageMin = BitConverter.ToUInt16(raw, o + 56);
            ushort usageMax = isRange ? BitConverter.ToUInt16(raw, o + 58) : usageMin;

            var proto = new HidField();
            proto.ReportType = reportType;
            proto.ReportId = reportId;
            proto.UsagePage = usagePage;
            proto.LinkCollection = link;
            proto.IsButton = isButton;
            if (isButton)
            {
                proto.BitSize = 1;
                proto.ReportCount = BitConverter.ToUInt16(raw, o + 16);
                proto.LogicalMin = 0;
                proto.LogicalMax = 1;
            }
            else
            {
                proto.BitSize = BitConverter.ToUInt16(raw, o + 18);
                proto.ReportCount = BitConverter.ToUInt16(raw, o + 20);
                uint expCode = BitConverter.ToUInt32(raw, o + 32) & 0xF;
                proto.UnitExp = expCode > 7 ? (int)expCode - 16 : (int)expCode;
                proto.Units = BitConverter.ToUInt32(raw, o + 36);
                proto.LogicalMin = BitConverter.ToInt32(raw, o + 40);
                proto.LogicalMax = BitConverter.ToInt32(raw, o + 44);
                proto.PhysicalMin = BitConverter.ToInt32(raw, o + 48);
                proto.PhysicalMax = BitConverter.ToInt32(raw, o + 52);
            }

            for (int u = usageMin; u <= usageMax && u <= 0xFFFF; u++)
            {
                var f = (HidField)proto.MemberwiseCloneField();
                f.Usage = (ushort)u;
                f.Path = CollectionPath(link) + "." + UsageNames.Get(usagePage, (ushort)u);
                _fields.Add(f);
            }
        }

        // ---------------------------------------------------------------- reading

        /// <summary>
        /// Reads every field. Each report is fetched once per call. Feature values win
        /// over input values that share the same path.
        /// </summary>
        public Dictionary<string, UpsReading> ReadAll()
        {
            var reports = new Dictionary<int, byte[]>();
            var result = new Dictionary<string, UpsReading>();
            foreach (HidField f in _fields)
            {
                UpsReading r = ReadField(f, reports);
                UpsReading existing;
                if (result.TryGetValue(f.Path, out existing))
                {
                    if (existing.Ok && !(r.Ok && f.ReportType == HidNative.ReportFeature && existing.Field.ReportType != HidNative.ReportFeature))
                        continue;
                }
                result[f.Path] = r;
            }
            return result;
        }

        /// <summary>Reads every field and returns them all, including duplicates (for diagnostics).</summary>
        public List<UpsReading> ReadAllFields()
        {
            var reports = new Dictionary<int, byte[]>();
            var list = new List<UpsReading>();
            foreach (HidField f in _fields) list.Add(ReadField(f, reports));
            return list;
        }

        private byte[] GetReport(int type, byte id, Dictionary<int, byte[]> cache)
        {
            int key = (type << 8) | id;
            byte[] buf;
            if (cache.TryGetValue(key, out buf)) return buf;

            int len = type == HidNative.ReportFeature ? _caps.FeatureReportByteLength : _caps.InputReportByteLength;
            buf = new byte[len];
            buf[0] = id;
            bool ok = type == HidNative.ReportFeature
                ? HidNative.HidD_GetFeature(_handle, buf, len)
                : HidNative.HidD_GetInputReport(_handle, buf, len);
            if (!ok) buf = null;
            cache[key] = buf;
            return buf;
        }

        private UpsReading ReadField(HidField f, Dictionary<int, byte[]> cache)
        {
            var r = new UpsReading();
            r.Field = f;
            byte[] report = GetReport(f.ReportType, f.ReportId, cache);
            if (report == null) return r;

            if (f.IsButton)
            {
                uint n = 64;
                var usages = new ushort[n];
                if (HidNative.HidP_GetUsages(f.ReportType, f.UsagePage, f.LinkCollection, usages, ref n,
                        _preparsed, report, (uint)report.Length) != HidNative.HIDP_STATUS_SUCCESS)
                    return r;
                r.Ok = true;
                for (int i = 0; i < n; i++)
                {
                    if (usages[i] == f.Usage) { r.Raw = 1; break; }
                }
                r.Value = r.Raw;
                return r;
            }

            uint raw;
            if (HidNative.HidP_GetUsageValue(f.ReportType, f.UsagePage, f.LinkCollection, f.Usage, out raw,
                    _preparsed, report, (uint)report.Length) != HidNative.HIDP_STATUS_SUCCESS)
                return r;

            long v = raw;
            if (f.LogicalMin < 0 && f.BitSize > 0)
            {
                if (f.BitSize >= 32)
                {
                    v = unchecked((int)raw);
                }
                else
                {
                    long sign = 1L << (f.BitSize - 1);
                    if ((v & sign) != 0) v -= 1L << f.BitSize;
                }
            }
            r.Raw = v;
            r.Ok = true;

            double scaled = v;
            bool hasPhysical = !(f.PhysicalMin == 0 && f.PhysicalMax == 0)
                               && !(f.PhysicalMin == f.LogicalMin && f.PhysicalMax == f.LogicalMax);
            if (hasPhysical && f.LogicalMax != f.LogicalMin)
            {
                scaled = (v - f.LogicalMin) * (double)(f.PhysicalMax - f.PhysicalMin)
                         / (f.LogicalMax - f.LogicalMin) + f.PhysicalMin;
            }
            r.Value = scaled * Math.Pow(10, f.EffectiveExp);

            if (f.IsStringIndex && v > 0)
                r.Text = ReadIndexedString((int)v);
            return r;
        }

        /// <summary>
        /// Writes a raw value to a feature field (e.g. UPS.PowerSummary.AudibleAlarmControl).
        /// Reads the current report first so other fields in the same report are preserved.
        /// </summary>
        public void WriteRaw(string path, long rawValue)
        {
            HidField field = null;
            foreach (HidField f in _fields)
            {
                if (f.ReportType == HidNative.ReportFeature && !f.IsButton && f.Path == path) { field = f; break; }
            }
            if (field == null) throw new ArgumentException("No writable feature field " + path);
            if (rawValue < field.LogicalMin || rawValue > field.LogicalMax)
                throw new ArgumentOutOfRangeException("rawValue", rawValue, "Outside " + field.LogicalMin + ".." + field.LogicalMax);

            int len = _caps.FeatureReportByteLength;
            var buf = new byte[len];
            buf[0] = field.ReportId;
            if (!HidNative.HidD_GetFeature(_handle, buf, len))
                throw new InvalidOperationException("Reading report " + field.ReportId + " failed (error " + Marshal.GetLastWin32Error() + ")");

            int status = HidNative.HidP_SetUsageValue(HidNative.ReportFeature, field.UsagePage, field.LinkCollection,
                field.Usage, unchecked((uint)rawValue), _preparsed, buf, (uint)len);
            if (status != HidNative.HIDP_STATUS_SUCCESS)
                throw new InvalidOperationException(string.Format("HidP_SetUsageValue failed (0x{0:X8})", status));

            if (!HidNative.HidD_SetFeature(_handle, buf, len))
                throw new InvalidOperationException("Writing report " + field.ReportId + " failed (error " + Marshal.GetLastWin32Error() + ")");
        }

        public void Dispose()
        {
            if (_preparsed != IntPtr.Zero)
            {
                HidNative.HidD_FreePreparsedData(_preparsed);
                _preparsed = IntPtr.Zero;
            }
            if (_handle != null) _handle.Dispose();
        }
    }

    internal static class HidFieldExtensions
    {
        public static HidField MemberwiseCloneField(this HidField f)
        {
            var c = new HidField();
            c.ReportType = f.ReportType; c.ReportId = f.ReportId; c.UsagePage = f.UsagePage; c.Usage = f.Usage;
            c.LinkCollection = f.LinkCollection; c.Path = f.Path; c.IsButton = f.IsButton; c.BitSize = f.BitSize;
            c.ReportCount = f.ReportCount; c.LogicalMin = f.LogicalMin; c.LogicalMax = f.LogicalMax;
            c.PhysicalMin = f.PhysicalMin; c.PhysicalMax = f.PhysicalMax; c.UnitExp = f.UnitExp; c.Units = f.Units;
            return c;
        }
    }
}
