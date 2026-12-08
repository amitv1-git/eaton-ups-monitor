// UpsProbe.exe - console tool that dumps every value the UPS reports.
//   UpsProbe.exe            one full dump with raw HID details
//   UpsProbe.exe --watch    refresh the resolved values every 2 seconds
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace UpsMonitor
{
    internal static class ProbeProgram
    {
        private static int Main(string[] args)
        {
            bool watch = args.Length > 0 && args[0] == "--watch";

            List<string> paths = UpsDevice.FindDevicePaths(UpsDevice.EatonVendorId);
            Console.WriteLine("HID interfaces with VID 0463: " + paths.Count);
            foreach (string p in paths) Console.WriteLine("  " + p);

            using (UpsDevice dev = UpsDevice.OpenFirst())
            {
                if (dev == null)
                {
                    Console.WriteLine("No Eaton UPS could be opened.");
                    return 1;
                }

                Console.WriteLine();
                Console.WriteLine(string.Format("Device : {0:X4}:{1:X4}  {2} / {3}  S/N {4}",
                    dev.VendorId, dev.ProductId, dev.Manufacturer, dev.Product, dev.SerialNumber));
                Console.WriteLine("Fields : " + dev.Fields.Count);
                Console.WriteLine();

                // UpsProbe.exe --get <path> : read one value via ReadAll (same path the app uses)
                if (args.Length == 2 && args[0] == "--get")
                {
                    UpsReading r;
                    if (dev.ReadAll().TryGetValue(args[1], out r))
                        Console.WriteLine(string.Format("{0}: ok={1} raw={2} type={3} value={4}",
                            args[1], r.Ok, r.Raw, r.Field.TypeName, r));
                    else
                        Console.WriteLine(args[1] + ": not found");
                    return 0;
                }

                // UpsProbe.exe --set <path> <raw value>
                if (args.Length == 3 && args[0] == "--set")
                {
                    long value = long.Parse(args[2], CultureInfo.InvariantCulture);
                    UpsReading before;
                    dev.ReadAll().TryGetValue(args[1], out before);
                    dev.WriteRaw(args[1], value);
                    Thread.Sleep(500);
                    UpsReading after;
                    dev.ReadAll().TryGetValue(args[1], out after);
                    Console.WriteLine(string.Format("{0}: {1} -> {2}", args[1],
                        before != null ? before.ToString() : "?", after != null ? after.ToString() : "?"));
                    return 0;
                }

                if (!watch)
                {
                    Console.WriteLine("T  ID   BITS  LOGICAL           PHYSICAL          EXP  UNITS     RAW         VALUE        PATH");
                    foreach (UpsReading r in dev.ReadAllFields())
                    {
                        HidField f = r.Field;
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{0}  {1,-3}  {2,-4}  {3,-16}  {4,-16}  {5,-3}  {6,-8:X}  {7,-10}  {8,-11}  {9}",
                            f.TypeName + (f.IsButton ? "b" : " "), f.ReportId, f.BitSize,
                            f.LogicalMin + ".." + f.LogicalMax, f.PhysicalMin + ".." + f.PhysicalMax,
                            f.UnitExp, f.Units, r.Ok ? r.Raw.ToString() : "-", r.ToString(), f.Path));
                    }
                    return 0;
                }

                while (true)
                {
                    Dictionary<string, UpsReading> values = dev.ReadAll();
                    var keys = new List<string>(values.Keys);
                    keys.Sort(StringComparer.Ordinal);
                    Console.Clear();
                    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + dev.Product + "  (Ctrl+C to quit)");
                    foreach (string k in keys)
                        Console.WriteLine(string.Format("{0,-60} {1}", k, values[k]));
                    Thread.Sleep(2000);
                }
            }
        }
    }
}
