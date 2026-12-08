// Bonjour (mDNS / DNS-SD) advertisement through Windows' built-in DNS-SD API
// (dnsapi.dll DnsServiceRegister, Windows 10 1809+), so no Bonjour install is needed.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace UpsMonitor.HomeKit
{
    internal sealed class DnsSdAdvertiser : IDisposable
    {
        private const uint DNS_REQUEST_PENDING = 9506;

        [StructLayout(LayoutKind.Sequential)]
        private struct DNS_SERVICE_REGISTER_REQUEST
        {
            public uint Version;
            public uint InterfaceIndex;
            public IntPtr pServiceInstance;
            public IntPtr pRegisterCompletionCallback;
            public IntPtr pQueryContext;
            public IntPtr hCredentials;
            public int unicastEnabled;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void RegisterComplete(uint status, IntPtr context, IntPtr instance);

        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DnsServiceConstructInstance(string serviceName, string hostName, IntPtr ip4, IntPtr ip6,
            ushort port, ushort priority, ushort weight, uint propertiesCount, string[] keys, string[] values);

        [DllImport("dnsapi.dll")]
        private static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);

        [DllImport("dnsapi.dll")]
        private static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);

        private readonly RegisterComplete _callback;   // kept alive for native callbacks
        private readonly object _sync = new object();
        private IntPtr _request = IntPtr.Zero;          // current registration (unmanaged, reused by DeRegister)

        public string LastError { get; private set; }
        public uint LastStatus { get; private set; }

        public DnsSdAdvertiser()
        {
            _callback = OnComplete;
        }

        private void OnComplete(uint status, IntPtr context, IntPtr instance)
        {
            LastStatus = status;
            if (status != 0) LastError = "Bonjour registration error " + status;
        }

        /// <summary>Advertises (or re-advertises with new TXT data) "name._hap._tcp.local".</summary>
        public void Register(string name, int port, Dictionary<string, string> txt)
        {
            lock (_sync)
            {
                Unregister();
                var keys = new List<string>(txt.Keys);
                var values = new List<string>();
                foreach (string k in keys) values.Add(txt[k]);

                IntPtr ip4 = IntPtr.Zero;
                IPAddress addr = LocalIPv4();
                if (addr != null)
                {
                    ip4 = Marshal.AllocHGlobal(4);
                    Marshal.Copy(addr.GetAddressBytes(), 0, ip4, 4);
                }
                string host = Dns.GetHostName() + ".local";
                IntPtr instance = DnsServiceConstructInstance(name + "._hap._tcp.local", host, ip4, IntPtr.Zero,
                    (ushort)port, 0, 0, (uint)keys.Count, keys.ToArray(), values.ToArray());
                // ip4 is copied into the instance; the small allocation is intentionally kept (rare re-registers).
                if (instance == IntPtr.Zero) { LastError = "Could not build the Bonjour record"; return; }

                var req = new DNS_SERVICE_REGISTER_REQUEST
                {
                    Version = 1,
                    InterfaceIndex = 0,
                    pServiceInstance = instance,
                    pRegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(_callback),
                };
                _request = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(DNS_SERVICE_REGISTER_REQUEST)));
                Marshal.StructureToPtr(req, _request, false);
                uint rc = DnsServiceRegister(_request, IntPtr.Zero);
                if (rc != DNS_REQUEST_PENDING) LastError = "Bonjour registration failed (" + rc + ")";
                else LastError = null;
            }
        }

        private void Unregister()
        {
            if (_request == IntPtr.Zero) return;
            // The request and instance memory stay allocated: Windows completes de-registration asynchronously.
            DnsServiceDeRegister(_request, IntPtr.Zero);
            _request = IntPtr.Zero;
        }

        public void Dispose()
        {
            lock (_sync) Unregister();
        }

        /// <summary>The IPv4 address of the interface that has a default gateway (the LAN the iPhone is on).</summary>
        public static IPAddress LocalIPv4()
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties p = ni.GetIPProperties();
                bool hasGateway = false;
                foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) hasGateway = true;
                if (!hasGateway) continue;
                foreach (UnicastIPAddressInformation a in p.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) return a.Address;
            }
            return null;
        }
    }
}
