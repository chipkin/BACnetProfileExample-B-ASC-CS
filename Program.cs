// SPDX-License-Identifier: CC0-1.0
// Public-domain example code (CC0) - see LICENSE. The CAS BACnet Stack itself is
// a separate, commercially licensed product and is not covered by CC0.
// =============================================================================
// BACnet Profile Example - B-ASC (Application Specific Controller) - C#
//
// This example shows the *minimum* needed to implement the BACnet "B-ASC" device
// profile with the CAS BACnet Stack for .NET, the package `Chipkin.CASBACnetStack`.
//
// A B-ASC is a small controller built for one job (ANSI/ASHRAE 135-2024, Annex
// L.4.3): a client reads what it measures and commands what it drives. Its
// mandatory services:
//
//     DS-RP-B  - respond to ReadProperty requests
//     DS-WP-B  - respond to WriteProperty requests
//     DM-DCC-B - respond to DeviceCommunicationControl requests
//
// plus the ability to be discovered (Who-Is / I-Am), which the package does by itself.
//
// The device: three outputs, and three inputs that show what the outputs do.
//
//     Device 389003          "Chipkin Example B-ASC"
//     Analog Output 1        "Chartreuse" (setpoint, 10..30 degrees Celsius, default 20)
//     Binary Output 1        "Fuchsia"    (a relay, default inactive)
//     Multi-State Output 1   "Indigo"     (a speed: On / Off / Auto, default On)
//     Analog Input  1        "Bronze"     (the temperature: follows Chartreuse)
//     Binary Input  1        "Emerald"    (the relay's feedback: follows Fuchsia)
//     Multi-State Input 1    "Hot Pink"   (the drive's speed: follows Indigo)
//     Network Port 1         "Vermilion"  (the BACnet/IP port - every device has one)
//
// Each object has a colour name, a convention shared across this example series.
//
// COMMANDS HAVE PRIORITIES. A client writes an output at a priority from 1 (life
// safety) to 16. The highest-priority command wins; writing NULL takes a command back,
// and with none left the output has its Relinquish_Default. `point.Value` is always the
// winning value: the package keeps the Priority_Array, this file never sees it.
//
// Keys: h = help, q = quit, up/down = change the Analog Input by +/-1.1.
// Options: dotnet run -c Release -- --help
// =============================================================================
using System;
using System.Diagnostics;
using System.IO;
using CASBACnetStackExample;
using Chipkin.BACnet;
using Stack = CASBACnetStack.CASBACnetStackAdapter;

namespace BACnetProfileExampleBASCCS
{
    internal static class Program
    {
        // -----------------------------------------------------------------------------
        // 1. Configuration: CHANGE ALL OF THIS BEFORE YOU SHIP
        //
        // Clients read everything in this block, and every discovery tool shows it to the
        // operator. Left as it is, your product announces itself as a Chipkin demo.
        // The full checklist for a new device:
        //   https://bacnetstack.com/documentation/getting-started/new-device-checklist/
        // -----------------------------------------------------------------------------
        private const string APP_NAME = "BACnet B-ASC (Application Specific Controller) Example - C#";
        private const string APP_VERSION = "1.0.0";

        // The device instance and name must both be unique on the whole BACnet internetwork,
        // so they must be configurable per unit: here with --deviceID and --deviceName.
        private const uint DEVICE_INSTANCE = 389003;
        private const string DEVICE_NAME = "Chipkin Example B-ASC";

        // Your BACnet Vendor Identifier. 389 is Chipkin's: request your own (free) at
        // https://bacnet.org/assigned-vendor-ids/ and change VENDOR_NAME to match it.
        private const ushort VENDOR_IDENTIFIER = 389;
        private const string VENDOR_NAME = "Chipkin Automation Systems";
        private const string MODEL_NAME = "CAS BACnet Stack Example - B-ASC";
        private const string DEVICE_DESCRIPTION =
            "Chipkin CAS BACnet Stack example - B-ASC (Application Specific Controller) profile. Demonstrates DS-RP-B + " +
            "DS-WP-B + DM-DCC-B: ReadProperty, WriteProperty and DeviceCommunicationControl with read-only sensor inputs " +
            "and commandable outputs.";

        // What a management station must send with DeviceCommunicationControl. Everyone can read
        // this default here, so give every unit its own with --dcc-password.
        private const string DEFAULT_DCC_PASSWORD = "example";

        private static readonly string[] STATES = { "On", "Off", "Auto" };
        private const double SETPOINT_DEFAULT = 20.0, SETPOINT_MINIMUM = 10.0, SETPOINT_MAXIMUM = 30.0;
        private const double HEARTBEAT_SECONDS = 5;

        // -----------------------------------------------------------------------------
        // 2. The actuator simulation (not BACnet code)
        //
        // This example drives no real valve, relay or fan. ON REAL HARDWARE, replace this
        // method: send each output's value to your hardware, and set the inputs to what you
        // measure. (To act at the moment of a command, give the output an onChange function.)
        //
        // The simulated valve can also come loose. While the file named by the environment
        // variable CAS_EXAMPLE_TEST_ACTUATOR_FAULT_FILE exists it counts as disconnected;
        // tests/failure_modes_test.py uses it. Nothing on the network can do it.
        // -----------------------------------------------------------------------------
        private static readonly string faultFile = Environment.GetEnvironmentVariable("CAS_EXAMPLE_TEST_ACTUATOR_FAULT_FILE");

        /// <summary>Called once a second.</summary>
        private static void SimulateActuators(Points points)
        {
            bool disconnected = File.Exists(faultFile);
            Reliability reliability = disconnected ? Reliability.NoOutput : Reliability.NoFaultDetected;
            if (points.Setpoint.Reliability != reliability)
            {
                Console.WriteLine($"Simulation: Analog Output 1 (Chartreuse) valve {(disconnected ? "disconnected" : "connected")}");
                // Status_Flags then shows FAULT by itself. The output still takes commands.
                points.Setpoint.Reliability = reliability;
            }
            if (!disconnected)
            {
                // The valve moves the temperature at most 1.0 degree a second.
                double distance = points.Setpoint.Value - points.Temperature.Value;
                points.Temperature.Value += Math.Clamp(distance, -1.0, 1.0);
            }
            points.RelayFeedback.Value = points.Relay.Value;
            points.DriveSpeed.Value = points.Speed.Value;
        }

        // -----------------------------------------------------------------------------
        // 3. The device and its objects
        // -----------------------------------------------------------------------------
        /// <summary>The six objects of this controller. The Network Port object is there already.</summary>
        private sealed class Points
        {
            public readonly AnalogPoint Setpoint, Temperature;
            public readonly BinaryPoint Relay, RelayFeedback;
            public readonly MultiStatePoint Speed, DriveSpeed;

            public Points(Device device)
            {
                Setpoint = device.AddAnalogOutput(1, "Chartreuse", EngineeringUnits.DegreesCelsius, SETPOINT_DEFAULT,
                    onWrite: CheckSetpoint, onChange: ShowChange);
                Relay = device.AddBinaryOutput(1, "Fuchsia", onChange: ShowChange);
                Speed = device.AddMultiStateOutput(1, "Indigo", STATES, onChange: ShowChange);
                Temperature = device.AddAnalogInput(1, "Bronze", EngineeringUnits.DegreesCelsius, 21.5);
                RelayFeedback = device.AddBinaryInput(1, "Emerald");
                DriveSpeed = device.AddMultiStateInput(1, "Hot Pink", STATES);
                device.Serve((ObjectType.NetworkPort, 1), PropertyIdentifier.ObjectName, "Vermilion");

                // The setpoint's range, so that a client can read it. Both properties are optional: enable, then serve.
                ServeLimit(device, PropertyIdentifier.MinPresValue, SETPOINT_MINIMUM);
                ServeLimit(device, PropertyIdentifier.MaxPresValue, SETPOINT_MAXIMUM);
            }

            private static void ServeLimit(Device device, PropertyIdentifier property, double limit)
            {
                device.OnStackThread(() => Stack.BACnetStack_SetPropertyEnabled(device.Instance, (ushort)ObjectType.AnalogOutput, 1, (uint)property, true));
                device.Serve((ObjectType.AnalogOutput, 1), property, limit);
            }

            /// <summary>Called before a client's command is stored. Refuse what the valve cannot do.</summary>
            private static void CheckSetpoint(ClientWrite<double> write)
            {
                if (!write.IsRelinquish && !(write.Value >= SETPOINT_MINIMUM && write.Value <= SETPOINT_MAXIMUM))
                    throw new WriteRefusedException(ErrorCode.ValueOutOfRange);
            }

            /// <summary>Called when an output has a new winning value. This is where a product drives its hardware.</summary>
            private static void ShowChange<T>(Point<T> point, T value) => Console.WriteLine($"{point.Name} is now {value}");
        }

        /// <summary>
        /// Switches off what a B-ASC does not need. Device also executes ReadPropertyMultiple, WritePropertyMultiple
        /// and SubscribeCOV.
        /// A product may well keep them: a profile is a minimum. This example is about the profile.
        /// Stack is the whole CAS BACnet Stack, function by function; OnStackThread calls it.
        /// </summary>
        private static void KeepToTheProfile(Device device)
        {
            const uint confirmedCov = 1, subscribeCov = 5, readMultiple = 14, writeMultiple = 16, unconfirmedCov = 28, subscribeProperty = 38;
            uint[] services = { confirmedCov, subscribeCov, readMultiple, writeMultiple, unconfirmedCov, subscribeProperty };
            foreach (uint service in services)
                device.OnStackThread(() => Stack.BACnetStack_SetServiceEnabled(device.Instance, service, false));
        }

        /// <summary>
        /// Broadcasts an I-Am, so that a management station sees DeviceCommunicationControl work: a station that sends
        /// DISABLE_INITIATION silences this, and ENABLE brings it back. A product does not need it.
        /// </summary>
        private static void Heartbeat(Device device)
        {
            try
            {
                device.Announce();
                Console.WriteLine($"Heartbeat: broadcast I-Am of device {device.Instance}");
            }
            catch (StackException)
            {
                // Silenced by a management station: the stack refuses to send.
            }
        }

        // -----------------------------------------------------------------------------
        // 4. Main(): read the options, create the device, then keep the simulation going
        // -----------------------------------------------------------------------------
        private static int Main(string[] args)
        {
            if (CASExampleHelper.HandleHelpAndVersionArgs(args, APP_NAME, APP_VERSION, showDeviceNameCliOption: true))
                return 0;
            CASExampleHelper.PrintVersion(APP_NAME, APP_VERSION);

            uint instance = CASExampleHelper.ParseDeviceIdArg(args, DEVICE_INSTANCE);
            string name = CASExampleHelper.ParseDeviceNameArg(args, DEVICE_NAME);
            var options = new DeviceOptions
            {
                VendorName = VENDOR_NAME,
                ModelName = MODEL_NAME,
                Description = DEVICE_DESCRIPTION,
                SoftwareVersion = APP_VERSION,
                Address = CASExampleHelper.ParseTextArg(args, "--address", null),
                Port = CASExampleHelper.ParsePortArg(args, 47808),
                Password = CASExampleHelper.ParseTextArg(args, "--dcc-password", DEFAULT_DCC_PASSWORD)
            };
            if (options.Password == DEFAULT_DCC_PASSWORD)
                Console.WriteLine("Warning: the password is the example's default, which everyone can read. Set your own with --dcc-password.");
            Console.WriteLine("FYI: DeviceCommunicationControl requires a password (--dcc-password).");

            try
            {
                using var device = new Device(instance, name, VENDOR_IDENTIFIER, options); // leaves the network at the end, whatever happens
                KeepToTheProfile(device);
                var points = new Points(device);
                Console.WriteLine($"Device {device.Instance} (\"{device.Name}\") ready on {device.Address}. Press h for help, q to quit.");

                // The device answers clients on its own thread. This loop is the application.
                var clock = Stopwatch.StartNew();
                double nextStep = 1, nextHeartbeat = HEARTBEAT_SECONDS;
                while (device.Wait(TimeSpan.FromSeconds(0.2))) // false: Ctrl+C
                {
                    if (clock.Elapsed.TotalSeconds >= nextStep)
                    {
                        nextStep++;
                        SimulateActuators(points);
                    }
                    if (clock.Elapsed.TotalSeconds >= nextHeartbeat)
                    {
                        nextHeartbeat += HEARTBEAT_SECONDS;
                        Heartbeat(device);
                    }
                    CASExampleHelper.KeyCommand key = CASExampleHelper.PollKey();
                    if (key == CASExampleHelper.KeyCommand.Quit)
                        break;
                    if (key == CASExampleHelper.KeyCommand.Help)
                        CASExampleHelper.PrintHelp(APP_NAME, APP_VERSION);
                    else if (key == CASExampleHelper.KeyCommand.ArrowUp || key == CASExampleHelper.KeyCommand.ArrowDown)
                    {
                        points.Temperature.Value += key == CASExampleHelper.KeyCommand.ArrowUp ? 1.1 : -1.1;
                        Console.WriteLine($"Analog Input 1 (Bronze) = {points.Temperature.Value:0.0}");
                    }
                }
            }
            catch (Exception error) when (error is TransportException || error is ArgumentException)
            {
                Console.Error.WriteLine("Error: " + error.Message); // the port is in use, or an option is wrong; the text says which
                return 1;
            }
            Console.WriteLine("Goodbye.");
            return 0;
        }
    }
}
