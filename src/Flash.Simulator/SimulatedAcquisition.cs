using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Web.Script.Serialization;

namespace Flash.IDA
{
    /// <summary>
    /// Narrow bridge so the directory/command protocol can be tested without a native DLL.
    /// Tracking descriptions always originate in GetNextScanCommand, never in the input file.
    /// </summary>
    public interface ISimulationEngine
    {
        int GetNextScanCommand(ref ScanCommand command);
        int ProcessScan(SimulatedSpectrum scan, string engineDescription);
        int AcknowledgeAgc(string engineDescription, double rtMinutes, double faimsCv);
    }

    internal sealed class NativeSimulationEngine : ISimulationEngine, IDisposable
    {
        private readonly SimulationNativeBridge wrapper;

        public NativeSimulationEngine(MethodParameters method)
        {
            wrapper = new SimulationNativeBridge(method);
        }

        public int GetNextScanCommand(ref ScanCommand command)
        {
            return wrapper.NextCommand(ref command);
        }

        public int ProcessScan(SimulatedSpectrum scan, string description)
        {
            return wrapper.Process(scan, description);
        }

        public int AcknowledgeAgc(string description, double rtMinutes, double faimsCv)
        {
            return wrapper.AcknowledgeAgc(description, rtMinutes, faimsCv);
        }

        public void Dispose() { wrapper.Dispose(); }
    }

    /// <summary>
    /// Version 1 is MS1-survey replay, NOT a virtual tandem mass spectrometer. It logs every
    /// MS2/MS3 command as unfulfilled, never manufactures a fragment spectrum or marks the
    /// target acquired. The original offline harness entry point remains unchanged.
    /// </summary>
    public sealed class SimulatedAcquisitionProcessor : ISimulatedScanProcessor
    {
        private readonly ISimulationEngine engine;
        private readonly TextWriter commands;
        private ScanCommand nextSurvey;
        private bool hasNextSurvey;
        private readonly string route;
        private readonly bool enforceRoute;
        private readonly CultureInfo culture = CultureInfo.InvariantCulture;

        public SimulatedAcquisitionProcessor(ISimulationEngine engine, TextWriter commands,
            string route = "", bool writeHeader = true, bool enforceRoute = false)
        {
            if (engine == null) throw new ArgumentNullException("engine");
            if (commands == null) throw new ArgumentNullException("commands");
            this.engine = engine;
            this.commands = commands;
            this.route = route;
            this.enforceRoute = enforceRoute;
            if (writeHeader) WriteHeader(commands);
        }

        internal static void WriteHeader(TextWriter commands)
        {
            commands.WriteLine("sequence\trt_seconds\ttracking_id\tms_level\tpriority\tdisposition\tprecursor_mz\tfaims_cv\tmono_mass\tcharge\tfaims_enabled\tadditional_precursor_mzs\tadditional_charges\tnative_tracking_id\treplay_route\tsource_faims_enabled\tsource_faims_cv\toriginal_scan_number");
            commands.Flush();
        }

        private void Log(SimulatedSpectrum scan, ScanCommand command, string disposition)
        {
            if (enforceRoute && !MatchesCv(scan, command))
                throw new InvalidOperationException("Native command CV differs from its isolated replay route at scan " + scan.Sequence);
            string precursor = "", mass = "", charge = "";
            var extraMzs = new List<string>();
            var extraCharges = new List<string>();
            // Stage 0 is the original precursor, including for MS3 commands.
            if (command.MsnLevel > 1)
            {
                mass = PositiveNumber(command.MonoMass);
                if (command.NumStages > 0 && command.Stages != null && command.Stages.Length > 0)
                {
                    precursor = PositiveNumber(command.Stages[0].PrecursorMz);
                    charge = Charge(command.Stages[0].ChargeState);
                    // The first nine slots belong to stage 0; never read stage-1 notches.
                    int count = command.Notches == null ? 0 :
                        Math.Max(0, Math.Min(9, Math.Min(command.Stage0NotchCount, command.Notches.Length)));
                    for (int i = 0; i < count; i++)
                    {
                        extraMzs.Add(PositiveNumber(command.Notches[i].PrecursorMz));
                        extraCharges.Add(Charge(command.Notches[i].ChargeState));
                    }
                }
            }
            commands.WriteLine(String.Join("\t", new[]
            {
                scan.Sequence.ToString(culture),
                (scan.RetentionTimeMinutes * 60.0).ToString("R", culture),
                (String.IsNullOrEmpty(route) ? "" : route + ":") + (command.ScanDescription ?? ""),
                command.MsnLevel.ToString(culture),
                command.Priority.ToString(culture),
                disposition,
                precursor,
                command.FaimsCv.ToString("R", culture),
                mass,
                charge,
                command.FaimsEnabled.ToString(culture),
                String.Join(",", extraMzs),
                String.Join(",", extraCharges),
                command.ScanDescription ?? "", route,
                scan.FaimsEnabled ? "1" : "0",
                scan.FaimsEnabled ? scan.FaimsCv.ToString("R", culture) : "",
                scan.InstrumentScanNumber.ToString(culture)
            }));
            commands.Flush();
        }

        private string PositiveNumber(double value)
        {
            return value > 0 && !Double.IsInfinity(value) ? value.ToString("R", culture) : "";
        }

        private string Charge(int value)
        {
            return value != 0 ? value.ToString(culture) : "";
        }

        private void DrainUntilSurvey(SimulatedSpectrum scan)
        {
            // An empty native queue returns an idle survey, NOT 0. Never drain unboundedly.
            for (int n = 0; n < 4096; n++)
            {
                var command = new ScanCommand();
                if (engine.GetNextScanCommand(ref command) != 1)
                    throw new IOException("GetNextScanCommand failed");
                // Observe-only commands cannot be fulfilled by survey-only replay.
                if (command.MsnLevel == 1 && command.ScanDescription != null &&
                    command.ScanDescription.Length >= 4 &&
                    (command.ScanDescription[3] == 'M' || command.ScanDescription[3] == 'W'))
                    throw new NotSupportedException("Disable monitor and window scans for survey-only replay.");
                if (command.MsnLevel == 1 && command.IsAgc == 0)
                {
                    if (String.IsNullOrEmpty(command.ScanDescription))
                        throw new IOException("Survey command has no engine tracking description");
                    nextSurvey = command;
                    hasNextSurvey = true;
                    return;
                }
                if (command.IsAgc != 0)
                {
                    // An AGC prescan has no meaningful spectrum for the engine: it resolves the
                    // pending entry by description, not by peaks. Do NOT invent MS2 evidence.
                    Log(scan, command, "agc_empty_ack");
                    if (engine.AcknowledgeAgc(command.ScanDescription,
                        scan.RetentionTimeMinutes, command.FaimsCv) < 0)
                        throw new IOException("AGC command acknowledgement failed");
                }
                else
                {
                    Log(scan, command, "unfulfilled");
                }
            }
            throw new IOException("Command drain exceeded safety bound without a survey");
        }

        internal static bool MatchesCv(SimulatedSpectrum scan, ScanCommand command)
        {
            bool enabled = command.FaimsEnabled != 0;
            return scan.FaimsEnabled == enabled && (!enabled || Math.Abs(scan.FaimsCv - command.FaimsCv) <= 0.15);
        }

        public void Process(SimulatedSpectrum scan)
        {
            if (scan.MsLevel != 1)
                throw new NotSupportedException("Simulation protocol v1 only replays MS1 survey spectra; " +
                    "MS2 requires a matched response provider and cannot be substituted from an unrelated RAW file.");
            if (!hasNextSurvey) DrainUntilSurvey(scan);

            ScanCommand survey = nextSurvey;
            hasNextSurvey = false;
            if (!MatchesCv(scan, survey))
                throw new InvalidOperationException("Source FAIMS CV disagrees with FLASHIda method command; " +
                    "strict replay cannot substitute spectra from another CV.");

            Log(scan, survey, "survey_echo");
            int result = engine.ProcessScan(scan, survey.ScanDescription);
            if (result < 0)
                throw new IOException("Native FLASHIda ProcessScan failed");

            // Flush decisions (including unfulfilled MS2 requests) before acknowledging the
            // incoming survey to the producer. The next survey is retained, not discarded.
            DrainUntilSurvey(scan);
        }
    }

    public sealed class ReplayGroup
    {
        public double? cv { get; set; }
        public int ms1_count { get; set; }
    }

    public sealed class ReplayPlan
    {
        public int schema_version { get; set; }
        public string mode { get; set; }
        public int scan_count { get; set; }
        public ReplayGroup[] replay_groups { get; set; }
        public ReplayGroup[] source_groups { get; set; }
        public double? requested_cv { get; set; }
        public int? max_scans { get; set; }

        public bool? all_source_ms1 { get; set; }

        private static Dictionary<string, int> Counts(ReplayGroup[] groups)
        {
            if (groups == null || groups.Length == 0)
                throw new FormatException("Missing replay CV groups");
            var result = new Dictionary<string, int>();
            foreach (var group in groups)
            {
                if (group == null || group.ms1_count <= 0 ||
                    (group.cv.HasValue && (Double.IsNaN(group.cv.Value) || Double.IsInfinity(group.cv.Value))))
                    throw new FormatException("Invalid replay CV group");
                string key = RoutedSimulationProcessor.Key(group.cv);
                if (result.ContainsKey(key)) throw new FormatException("Duplicate replay CV group");
                result.Add(key, group.ms1_count);
            }
            return result;
        }

        public void Validate()
        {
            if (schema_version != 1 || (mode != "recorded-cv" && mode != "native-cycle") || scan_count <= 0)
                throw new FormatException("Invalid replay-plan.json");
            var replay = Counts(replay_groups);
            // Older V1 manifests may omit source_groups. In that case only replay counts
            // can be verified; do not infer completeness from omitted source evidence.
            var source = source_groups == null ? null : Counts(source_groups);
            if (replay.Values.Sum(n => (long)n) != scan_count)
                throw new FormatException("Replay group counts disagree with scan count");
            if (max_scans.HasValue && (max_scans.Value <= 0 || scan_count > max_scans.Value))
                throw new FormatException("Invalid replay scan limit");
            if (requested_cv.HasValue && (Double.IsNaN(requested_cv.Value) || Double.IsInfinity(requested_cv.Value) ||
                replay_groups.Any(g => !g.cv.HasValue || Math.Abs(g.cv.Value - requested_cv.Value) > .01)))
                throw new FormatException("Requested CV disagrees with replay groups");
            if (source != null)
            {
                foreach (var item in replay)
                    if (!source.ContainsKey(item.Key) || item.Value > source[item.Key])
                        throw new FormatException("Replay count exceeds source CV count");
                long selected = source_groups.Where(g => !requested_cv.HasValue ||
                    (g.cv.HasValue && Math.Abs(g.cv.Value - requested_cv.Value) <= .01)).Sum(g => (long)g.ms1_count);
                if (scan_count != Math.Min(selected, max_scans.HasValue ? (long)max_scans.Value : selected))
                    throw new FormatException("Replay count disagrees with selected source and scan limit");
                if (all_source_ms1.HasValue && all_source_ms1.Value != (source.Values.Sum(n => (long)n) == scan_count))
                    throw new FormatException("Incorrect all_source_ms1 flag");
            }
            else if (all_source_ms1.HasValue)
                throw new FormatException("Completeness claim requires source groups");
            if (mode == "native-cycle" && replay_groups.Length > 1 && replay_groups.Any(g => !g.cv.HasValue))
                throw new FormatException("Native-cycle replay cannot mix FAIMS on/off");
        }
    }

    /// <summary>
    /// Chronological dispatch to one persistent native engine per recorded CV.
    /// No engine sees another CV's survey or exclusion state. This is a fixed
    /// acquisition replay, not an emulation of cross-CV adaptive scheduling.
    /// </summary>
    public sealed class RoutedSimulationProcessor : ISimulatedScanProcessor, IDisposable
    {
        private sealed class Route
        {
            public ISimulationEngine Engine;
            public SimulatedAcquisitionProcessor Processor;
            public int Expected;
            public int Seen;
        }

        private readonly Dictionary<string, Route> routes = new Dictionary<string, Route>();
        private bool disposed;

        internal static string Key(double? cv)
        {
            return cv.HasValue ? (cv.Value == 0 ? "0" : cv.Value.ToString("R", CultureInfo.InvariantCulture)) : "off";
        }

        public RoutedSimulationProcessor(ReplayGroup[] groups, TextWriter commands,
            Func<double?, string, ISimulationEngine> factory)
        {
            SimulatedAcquisitionProcessor.WriteHeader(commands);
            try
            {
                if (groups == null || factory == null) throw new ArgumentNullException();
                var keys = new HashSet<string>();
                foreach (var group in groups)
                    if (group == null || group.ms1_count <= 0 || !keys.Add(Key(group.cv)))
                        throw new FormatException("Invalid or duplicate route group");
                for (int i = 0; i < groups.Length; ++i)
                {
                    var g = groups[i];
                    string routeName = "cv_route_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    var engine = factory(g.cv, routeName);
                    var entry = new Route { Engine = engine, Expected = g.ms1_count };
                    routes.Add(Key(g.cv), entry);
                    entry.Processor = new SimulatedAcquisitionProcessor(engine, commands, routeName,
                        writeHeader: false, enforceRoute: true);
                }
            }
            catch { try { Dispose(); } catch { /* Preserve construction error. */ } throw; }
        }

        public void Process(SimulatedSpectrum scan)
        {
            Route route;
            if (disposed || !routes.TryGetValue(Key(scan.FaimsEnabled ? (double?)scan.FaimsCv : null), out route))
                throw new InvalidOperationException("Spectrum CV was not declared in the replay plan at sequence " + scan.Sequence);
            if (route.Seen >= route.Expected)
                throw new InvalidOperationException("Too many spectra for recorded CV at sequence " + scan.Sequence);
            route.Processor.Process(scan);
            ++route.Seen;
        }

        public void VerifyComplete()
        {
            if (routes.Values.Any(r => r.Seen != r.Expected))
                throw new IOException("Replay ended before every declared CV scan was processed");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            var errors = new List<Exception>();
            foreach (var route in routes.Values)
            {
                var disposable = route.Engine as IDisposable;
                try { if (disposable != null) disposable.Dispose(); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count != 0) throw new AggregateException("Route disposal failed", errors);
        }
    }

    /// <summary>Audit strict single-engine replay against the declared per-CV counts.</summary>
    public sealed class StrictReplayProcessor : ISimulatedScanProcessor
    {
        private readonly ISimulatedScanProcessor processor;
        private readonly Dictionary<string, int> remaining;
        public StrictReplayProcessor(ReplayGroup[] groups, ISimulatedScanProcessor processor)
        {
            this.processor = processor;
            remaining = groups.ToDictionary(g => RoutedSimulationProcessor.Key(g.cv), g => g.ms1_count);
        }

        public void Process(SimulatedSpectrum spectrum)
        {
            string key = RoutedSimulationProcessor.Key(spectrum.FaimsEnabled ? (double?)spectrum.FaimsCv : null);
            int count;
            if (!remaining.TryGetValue(key, out count) || count <= 0)
                throw new InvalidOperationException("Unexpected source CV or excess scan count in strict replay");
            processor.Process(spectrum);
            remaining[key] = count - 1;
        }

        public void VerifyComplete()
        {
            if (remaining.Values.Any(n => n != 0))
                throw new IOException("Strict replay ended before every declared CV scan was processed");
        }
    }

    public static class SimulationAcquisitionCli
    {
        public const string Switch = "--simulate-directory";

        public static bool IsInvocation(string[] args)
        {
            return args != null && args.Length > 0 && args[0] == Switch;
        }

        /// <summary>Flash.Simulator.exe --simulate-directory DIRECTORY METHOD.json</summary>
        public static int Run(string[] args)
        {
            if (args.Length != 3)
            {
                Console.Error.WriteLine("Usage: Flash.Simulator.exe --simulate-directory DIRECTORY METHOD.json");
                return 2;
            }
            try
            {
                string directory = Path.GetFullPath(args[1]);
                string methodPath = Path.GetFullPath(args[2]);
                if (!File.Exists(methodPath))
                    throw new FileNotFoundException("Simulation method not found", methodPath);
                Directory.CreateDirectory(directory);
                string commandsPath = Path.Combine(directory, "commands.tsv");
                if (File.Exists(commandsPath))
                    throw new IOException("Refusing to overwrite an earlier acquisition: " + commandsPath);

                MethodParameters parameters = MethodParameters.Load(methodPath);
                string planPath = Path.Combine(directory, "replay-plan.json");
                var serializer = new JavaScriptSerializer();
                ReplayPlan plan = File.Exists(planPath) ?
                    serializer.Deserialize<ReplayPlan>(File.ReadAllText(planPath)) : null;
                if (File.Exists(planPath) && plan == null) throw new FormatException("Invalid replay-plan.json");
                if (plan != null) plan.Validate();
                if (File.Exists(Path.Combine(directory, "replay-consumer.json")))
                    throw new IOException("Refusing to overwrite an earlier replay completion receipt");
                using (var stream = new FileStream(commandsPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    if (plan != null && plan.mode == "recorded-cv")
                    {
                        using (var router = new RoutedSimulationProcessor(plan.replay_groups, writer, (cv, route) =>
                        {
                            var effective = MethodParameters.Load(methodPath);
                            effective.Config.Faims.CVValues = cv.HasValue ? new[] { cv.Value } : new double[0];
                            effective.Config.Faims.MaxCVSkip = 0;
                            string logFolder = Path.Combine(directory, route);
                            Directory.CreateDirectory(logFolder);
                            effective.Config.Runtime.LogDir = logFolder;
                            File.WriteAllText(Path.Combine(logFolder, "effective-method.json"),
                                MethodConfigSerializer.Serialize(effective.Config));
                            return new NativeSimulationEngine(effective);
                        }))
                        {
                            new SimulationDirectoryConsumer(directory, router).Run(router.VerifyComplete);
                        }
                    }
                    else
                    {
                        if (plan != null)
                        {
                            var configured = new HashSet<string>((parameters.Config.Faims.CVValues ?? new double[0])
                                .Select(cv => RoutedSimulationProcessor.Key(cv)));
                            if (configured.Count == 0) configured.Add("off");
                            var selected = plan.source_groups ?? plan.replay_groups;
                            if (plan.requested_cv.HasValue)
                                selected = selected.Where(g => g.cv.HasValue && Math.Abs(g.cv.Value - plan.requested_cv.Value) <= .01).ToArray();
                            var expected = new HashSet<string>(selected.Select(g => RoutedSimulationProcessor.Key(g.cv)));
                            if (!expected.SetEquals(configured))
                                throw new InvalidOperationException("Native-cycle method CVs do not match selected source CVs.");
                        }
                        parameters.Config.Runtime.LogDir = Path.Combine(directory, "native_cycle");
                        Directory.CreateDirectory(parameters.Config.Runtime.LogDir);
                        File.WriteAllText(Path.Combine(parameters.Config.Runtime.LogDir, "effective-method.json"),
                            MethodConfigSerializer.Serialize(parameters.Config));
                        using (var engine = new NativeSimulationEngine(parameters))
                        {
                            var processor = new SimulatedAcquisitionProcessor(engine, writer);
                            if (plan == null)
                                new SimulationDirectoryConsumer(directory, processor).Run();
                            else
                            {
                                var strict = new StrictReplayProcessor(plan.replay_groups, processor);
                                new SimulationDirectoryConsumer(directory, strict).Run(strict.VerifyComplete);
                            }
                        }
                    }
                }
                if (plan != null)
                    SimulationProtocol.WriteAtomic(Path.Combine(directory, "replay-consumer.json"),
                        serializer.Serialize(new { schema_version = 1, mode = plan.mode,
                            state = "complete", scan_count = plan.scan_count }));
                Console.WriteLine("Simulation complete. Commands: " + commandsPath);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FLASHIda simulation failed: " + ex);
                return 1;
            }
        }
    }
}
