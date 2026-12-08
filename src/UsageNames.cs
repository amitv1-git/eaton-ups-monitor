// Names for the HID Power Device (0x84) and Battery System (0x85) usage pages,
// from the USB "HID Usage Tables for Power Devices" spec. Used to build
// NUT-style paths such as UPS.PowerSummary.RemainingCapacity.
using System.Collections.Generic;

namespace UpsMonitor
{
    internal static class UsageNames
    {
        private static readonly Dictionary<int, string> Names = new Dictionary<int, string>();

        static UsageNames()
        {
            // Page 0x84 - Power Device
            Add(0x84, 0x01, "iName"); Add(0x84, 0x02, "PresentStatus"); Add(0x84, 0x03, "ChangedStatus");
            Add(0x84, 0x04, "UPS"); Add(0x84, 0x05, "PowerSupply");
            Add(0x84, 0x10, "BatterySystem"); Add(0x84, 0x11, "BatterySystemID");
            Add(0x84, 0x12, "Battery"); Add(0x84, 0x13, "BatteryID");
            Add(0x84, 0x14, "Charger"); Add(0x84, 0x15, "ChargerID");
            Add(0x84, 0x16, "PowerConverter"); Add(0x84, 0x17, "PowerConverterID");
            Add(0x84, 0x18, "OutletSystem"); Add(0x84, 0x19, "OutletSystemID");
            Add(0x84, 0x1A, "Input"); Add(0x84, 0x1B, "InputID");
            Add(0x84, 0x1C, "Output"); Add(0x84, 0x1D, "OutputID");
            Add(0x84, 0x1E, "Flow"); Add(0x84, 0x1F, "FlowID");
            Add(0x84, 0x20, "Outlet"); Add(0x84, 0x21, "OutletID");
            Add(0x84, 0x22, "Gang"); Add(0x84, 0x23, "GangID");
            Add(0x84, 0x24, "PowerSummary"); Add(0x84, 0x25, "PowerSummaryID");
            Add(0x84, 0x30, "Voltage"); Add(0x84, 0x31, "Current"); Add(0x84, 0x32, "Frequency");
            Add(0x84, 0x33, "ApparentPower"); Add(0x84, 0x34, "ActivePower"); Add(0x84, 0x35, "PercentLoad");
            Add(0x84, 0x36, "Temperature"); Add(0x84, 0x37, "Humidity"); Add(0x84, 0x38, "BadCount");
            Add(0x84, 0x40, "ConfigVoltage"); Add(0x84, 0x41, "ConfigCurrent"); Add(0x84, 0x42, "ConfigFrequency");
            Add(0x84, 0x43, "ConfigApparentPower"); Add(0x84, 0x44, "ConfigActivePower");
            Add(0x84, 0x45, "ConfigPercentLoad"); Add(0x84, 0x46, "ConfigTemperature"); Add(0x84, 0x47, "ConfigHumidity");
            Add(0x84, 0x50, "SwitchOnControl"); Add(0x84, 0x51, "SwitchOffControl"); Add(0x84, 0x52, "ToggleControl");
            Add(0x84, 0x53, "LowVoltageTransfer"); Add(0x84, 0x54, "HighVoltageTransfer");
            Add(0x84, 0x55, "DelayBeforeReboot"); Add(0x84, 0x56, "DelayBeforeStartup");
            Add(0x84, 0x57, "DelayBeforeShutdown"); Add(0x84, 0x58, "Test"); Add(0x84, 0x59, "ModuleReset");
            Add(0x84, 0x5A, "AudibleAlarmControl");
            Add(0x84, 0x60, "Present"); Add(0x84, 0x61, "Good"); Add(0x84, 0x62, "InternalFailure");
            Add(0x84, 0x63, "VoltageOutOfRange"); Add(0x84, 0x64, "FrequencyOutOfRange"); Add(0x84, 0x65, "Overload");
            Add(0x84, 0x66, "OverCharged"); Add(0x84, 0x67, "OverTemperature"); Add(0x84, 0x68, "ShutdownRequested");
            Add(0x84, 0x69, "ShutdownImminent"); Add(0x84, 0x6B, "SwitchOnOff"); Add(0x84, 0x6C, "Switchable");
            Add(0x84, 0x6D, "Used"); Add(0x84, 0x6E, "Boost"); Add(0x84, 0x6F, "Buck");
            Add(0x84, 0x70, "Initialized"); Add(0x84, 0x71, "Tested"); Add(0x84, 0x72, "AwaitingPower");
            Add(0x84, 0x73, "CommunicationLost");
            Add(0x84, 0xFD, "iManufacturer"); Add(0x84, 0xFE, "iProduct"); Add(0x84, 0xFF, "iSerialNumber");

            // Page 0x85 - Battery System
            Add(0x85, 0x01, "SMBBatteryMode"); Add(0x85, 0x02, "SMBBatteryStatus"); Add(0x85, 0x03, "SMBAlarmWarning");
            Add(0x85, 0x04, "SMBChargerMode"); Add(0x85, 0x05, "SMBChargerStatus");
            Add(0x85, 0x28, "ManufacturerAccess"); Add(0x85, 0x29, "RemainingCapacityLimit");
            Add(0x85, 0x2A, "RemainingTimeLimit"); Add(0x85, 0x2B, "AtRate"); Add(0x85, 0x2C, "CapacityMode");
            Add(0x85, 0x2D, "BroadcastToCharger"); Add(0x85, 0x2E, "PrimaryBattery"); Add(0x85, 0x2F, "ChargeController");
            Add(0x85, 0x40, "TerminateCharge"); Add(0x85, 0x41, "TerminateDischarge");
            Add(0x85, 0x42, "BelowRemainingCapacityLimit"); Add(0x85, 0x43, "RemainingTimeLimitExpired");
            Add(0x85, 0x44, "Charging"); Add(0x85, 0x45, "Discharging"); Add(0x85, 0x46, "FullyCharged");
            Add(0x85, 0x47, "FullyDischarged"); Add(0x85, 0x48, "ConditioningFlag"); Add(0x85, 0x49, "AtRateOK");
            Add(0x85, 0x4A, "SMBErrorCode"); Add(0x85, 0x4B, "NeedReplacement");
            Add(0x85, 0x60, "AtRateTimeToFull"); Add(0x85, 0x61, "AtRateTimeToEmpty"); Add(0x85, 0x62, "AverageCurrent");
            Add(0x85, 0x63, "MaxError"); Add(0x85, 0x64, "RelativeStateOfCharge"); Add(0x85, 0x65, "AbsoluteStateOfCharge");
            Add(0x85, 0x66, "RemainingCapacity"); Add(0x85, 0x67, "FullChargeCapacity"); Add(0x85, 0x68, "RunTimeToEmpty");
            Add(0x85, 0x69, "AverageTimeToEmpty"); Add(0x85, 0x6A, "AverageTimeToFull"); Add(0x85, 0x6B, "CycleCount");
            Add(0x85, 0x80, "BattPackModelLevel"); Add(0x85, 0x81, "InternalChargeController");
            Add(0x85, 0x82, "PrimaryBatterySupport"); Add(0x85, 0x83, "DesignCapacity"); Add(0x85, 0x84, "SpecificationInfo");
            Add(0x85, 0x85, "ManufactureDate"); Add(0x85, 0x86, "SerialNumber"); Add(0x85, 0x87, "iManufacturerName");
            Add(0x85, 0x88, "iDeviceName"); Add(0x85, 0x89, "iDeviceChemistry"); Add(0x85, 0x8A, "ManufacturerData");
            Add(0x85, 0x8B, "Rechargeable"); Add(0x85, 0x8C, "WarningCapacityLimit");
            Add(0x85, 0x8D, "CapacityGranularity1"); Add(0x85, 0x8E, "CapacityGranularity2");
            Add(0x85, 0x8F, "iOEMInformation");
            Add(0x85, 0xC0, "InhibitCharge"); Add(0x85, 0xC1, "EnablePolling"); Add(0x85, 0xC2, "ResetToZero");
            Add(0x85, 0xD0, "ACPresent"); Add(0x85, 0xD1, "BatteryPresent"); Add(0x85, 0xD2, "PowerFail");
            Add(0x85, 0xD3, "AlarmInhibited"); Add(0x85, 0xD4, "ThermistorUnderRange"); Add(0x85, 0xD5, "ThermistorHot");
            Add(0x85, 0xD6, "ThermistorCold"); Add(0x85, 0xD7, "ThermistorOverRange");
            Add(0x85, 0xD8, "VoltageOutOfRange"); Add(0x85, 0xD9, "CurrentOutOfRange");
            Add(0x85, 0xDA, "CurrentNotRegulated"); Add(0x85, 0xDB, "VoltageNotRegulated"); Add(0x85, 0xDC, "MasterMode");
        }

        private static void Add(int page, int usage, string name)
        {
            Names[(page << 16) | usage] = name;
        }

        public static string Get(ushort page, ushort usage)
        {
            string name;
            if (Names.TryGetValue((page << 16) | usage, out name)) return name;
            return string.Format("{0:X4}.{1:X4}", page, usage);
        }
    }
}
