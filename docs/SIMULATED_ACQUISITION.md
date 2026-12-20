# Simulated acquisition (experimental; no instrument required)

This mode is **not** the Thermo instrument acquisition path. It uses a fresh
shared directory containing versioned scan packets and a status handshake.
Production `MsScanArrived` callbacks, `DataPipe`, and the existing offline
positional test harness remain unchanged.

## Start FLASHIda on Windows

Build **`src/Flash.Simulator.sln`**, not `src/Flash.sln`. The latter is the
real instrument controller and still needs Thermo's proprietary iAPI assemblies.
The new simulator solution contains only instrument-independent sources.

Install Visual Studio 2022, the .NET desktop development workload and the
.NET Framework 4.8 targeting pack, then open Developer PowerShell:

```powershell
nuget restore .\src\Flash.Simulator.sln
msbuild .\src\Flash.Simulator.sln /t:Build /p:Configuration=Debug /p:Platform=x64 /m
```

Alternatively, build without Visual Studio using the .NET 8 SDK, the .NET
Framework 4.8 developer pack and the NuGet command-line executable. From the
repository root in PowerShell:

```powershell
$tools = Join-Path $env:LOCALAPPDATA "NuGetTools"
New-Item -ItemType Directory -Force $tools | Out-Null
Invoke-WebRequest -Uri "https://dist.nuget.org/win-x86-commandline/latest/nuget.exe" -OutFile "$tools\nuget.exe"
& "$tools\nuget.exe" restore .\src\Flash.Simulator.Tests\packages.config -PackagesDirectory .\src\packages -NonInteractive
dotnet msbuild .\src\Flash.Simulator.sln /t:Build /p:Configuration=Debug /p:Platform=x64 /m
```

Restoring the packages.config directly avoids NuGet's automatic discovery of
older .NET Framework MSBuild installations. The SDK supplies the modern
MSBuild used for compilation.

Run the standalone NUnit tests without any Thermo dependencies:

```powershell
.\src\packages\NUnit.ConsoleRunner.3.16.3\tools\nunit3-console.exe `
  .\src\Flash.Simulator.Tests\bin\x64\Debug\Flash.Simulator.Tests.dll --noresult
```

The compiled simulator copies the repository's native OpenMS DLLs and shared
data into its output directory. Native replay requires a compatible
native `OpenMS.dll` (the committed DLL may be older than the current bridge).

Start the standalone executable with:

```powershell
.\src\Flash.Simulator\bin\x64\Debug\Flash.Simulator.exe `
  --simulate-directory "C:\flashida_sim\replay_example" "C:\flashida\method.json"
```

The directory must be new: do not reuse one with `consumer_status.json` or
`commands.tsv` from a previous run. It can be created by the consumer.
A complete replay-plan.json is required for every acquisition, including single-CV and FAIMS-off runs. The consumer supports recorded-CV routing or strict native-cycle replay. This command **does not** connect to Thermo iAPI.

## Supply spectra from a producer

Any producer implementing the protocol below can supply centroided MS1 spectra.
For a minimal transport smoke test, use a fresh directory and a method configured
with FAIMS disabled (or set the packet's FAIMS flag and CV to match a single-CV method). In PowerShell, publish one synthetic survey and the completion
marker before starting the simulator (use the same directory in both commands):

```powershell
$run = Join-Path $env:TEMP ("flashida-replay-" + [Guid]::NewGuid().ToString("N"))
$scans = Join-Path $run "scans"
New-Item -ItemType Directory -Path $scans -Force | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding($false)
$packet = Join-Path $scans "scan_00000001.scan"
$header = @("#FLASHIDA_SIM_V1", 1, 30, 1, 0, 0, 1) -join "`t"
[IO.File]::WriteAllText("$packet.tmp", "$header`n500.25`t1000`n500.75`t500`n", $utf8)
Move-Item "$packet.tmp" $packet
$done = Join-Path $run "producer_complete.json"
[IO.File]::WriteAllText("$done.tmp", '{"schema_version":1,"scan_count":1}', $utf8)
Move-Item "$done.tmp" $done
$plan = Join-Path $run "replay-plan.json"
[IO.File]::WriteAllText("$plan.tmp", '{"schema_version":1,"mode":"recorded-cv","scan_count":1,"source_groups":[{"cv":null,"ms1_count":1}],"replay_groups":[{"cv":null,"ms1_count":1}],"requested_cv":null,"max_scans":null,"all_source_ms1":true}', $utf8)
Move-Item "$plan.tmp" $plan
.\src\Flash.Simulator\bin\x64\Debug\Flash.Simulator.exe --simulate-directory $run "C:\path\to\method.json"
$LASTEXITCODE
Get-Content (Join-Path $run "consumer_status.json")
Get-Content (Join-Path $run "commands.tsv")
```

Expect exit code 0, state `complete`, both sequence counters equal to 1, no queued or processing scans, and a `survey_echo` command. Native engine counters may differ from transport counters. This checks transport and native initialization, not proteoform detection.
For real replay, convert source data to centroided MS1 spectra and preserve
scan order, retention times, original scan numbers and FAIMS metadata.
A producer may run on Windows or another system sharing the directory.
Complete expensive input preparation before starting the consumer to avoid
its input timeout. Use a matching native engine and method configuration.

## Wire protocol v1

The producer writes **atomically** to `scans/scan_00000001.scan` using
a temporary file of the same basename plus `.tmp`. File format is UTF-8
(tab-separated, invariant decimal separator), with:

```text
#FLASHIDA_SIM_V1  <sequence> <RT_seconds> <MS_level> <faims_enabled_0_or_1> <CV> <original_scan_number>
<m/z> <intensity>
...
```

The fields shown separated by spaces above are actually separated by TABs.
The native tracking ID **must not** appear in the packet: the consumer dequeues
its own engine-issued survey command and echoes its `ScanDescription` when
calling `ProcessScan`. The original instrument scan number is only for logs.
RT is recorded in seconds on disk and converted to minutes at the C++ bridge.

After all published packets, the producer atomically writes
`producer_complete.json`: `{"schema_version":1,"scan_count":N}`.

FLASHIda atomically updates `consumer_status.json`:

```json
{
  "schema_version": 1,
  "state": "running",
  "last_received_sequence": 5,
  "last_completed_sequence": 3,
  "queued_scans": 1,
  "processing_scans": 1,
  "idle": false,
  "error": "",
  "updated_utc": "2026-11-23T18:00:00Z"
}
```

The producer may fast-forward only when **its own last published sequence**
equals the consumer's last completed sequence and no work is queued or running.
This protects against a stale `idle` snapshot between publishing a file and
the consumer accepting it. A producer implementing adaptive pacing can otherwise advance at wall-clock rate, preserving the original RT gaps. Pacing is a producer responsibility.

The consumer accepts scans in strict sequence order, never drops a queued
scan on successful completion, and only advances the completion counter after native processing and
command draining return. No progress after the configured input timeout
(15 minutes by default) fails the run rather than reporting success.

The consumer's `commands.tsv` records `survey_echo`, `agc_empty_ack`,
and `unfulfilled` scan commands. A completed run requires all scans
to be acknowledged and an explicit producer completion marker.

## Command diagnostics

The command log has one row per command, not one row per isolation window.
The original thirteen columns retain their order; five route/source columns follow.

| Column | Meaning |
|---|---|
| sequence | Input survey sequence associated with logging |
| rt_seconds | Input survey retention time in seconds, not necessarily the original decision survey |
| tracking_id | Route-namespaced command description in recorded-CV mode; otherwise native description |
| ms_level | Requested scan level |
| priority | Native command priority |
| disposition | survey_echo, agc_empty_ack or unfulfilled |
| precursor_mz | Stage-0 anchor isolation center (m/z) |
| faims_cv | Native command compensation voltage (V) |
| mono_mass | Native stage-0 monoisotopic mass (Da) |
| charge | Stage-0 anchor charge |
| faims_enabled | Native FAIMS flag (0 or 1) |
| additional_precursor_mzs | Comma-separated stage-0 extra isolation centers |
| additional_charges | Corresponding comma-separated extra charges |
| native_tracking_id | Unmodified native command description |
| replay_route | Route identifier (empty for single engine) |
| source_faims_enabled | Recorded spectrum FAIMS flag |
| source_faims_cv | Recorded CV, blank when FAIMS is off |
| original_scan_number | Recorded instrument scan number |

The mass is supplied by the native engine, not calculated from the isolation
center. For MS3, these fields still describe stage 0, not the fragment precursor.
Stage-1 notches are not exported. The two additional-window lists preserve
native order and positional alignment, including empty entries for unavailable
values. At most nine extra windows are exported, bounded by the native array
length. Missing/nonpositive/nonfinite mass or m/z and zero charge are blank.
MS1 commands have blank precursor diagnostics. Numeric formatting is invariant
culture. Readers should select columns by header name; the scan packet and
status protocol remain version 1. No acquisition decision is changed by logging.

## Deliberate version-1 limitations

* **Only MS1 survey packets are processed.** Recorded MS2 spectra are
  **not** treated as arbitrary responses to acquisition requests.
* Requested MS2/MS3 commands are reported as **unfulfilled**; this version
  cannot establish that any targeted MS2 was acquired.
* An empty AGC acknowledgement is permitted because the native engine needs
  only the tracking description to clear its pending AGC bookkeeping.
* The C++ engine still uses real elapsed time for some scheduling decisions;
  accelerated replay is a software integration test, **not** proof that
  time-sensitive acquisition decisions match a physical Eclipse run.
* Recorded-CV replay isolates native state per CV; strict native-cycle replay rejects mismatched survey commands. Both require a complete replay plan.
* C# code runs on Windows and requires the same native OpenMS DLL build as the
  installed FLASHIda engine. No proprietary Thermo dependency should be
  added to commits or to the simulation packet format.

For a managed-only build (including CI), pass `/p:CopyNativeDependencies=false` to MSBuild. This skips copying native DLLs and OpenMS shared data; it does not produce a runnable native replay deployment. The default build still requires the native dependencies. Override `/p:NativeRuntimeDirectory=C:\\runtime\\bin /p:NativeDataDirectory=C:\\runtime\\share\\OpenMS` to deploy a matching native build. Use a clean output directory when changing runtime versions. An explicitly configured `OPENMS_DATA_PATH` takes precedence over the executable-relative `share/OpenMS` fallback. Run `Flash.Simulator.exe --check-runtime` to test native DLL loading, required exports and data-directory discovery without constructing an acquisition engine; this does not certify ABI semantics.

The standalone NUnit suite validates the managed transport and command handling with a fake engine. Native replay additionally requires a compatible OpenMS build; a passing managed suite alone does not establish native compatibility.

## Phase-containers compatibility

This port uses the upstream ScanCommand layout, including WitnessProbability. Survey-only replay requires monitor and window scans to be disabled; these commands are rejected rather than mistaken for survey scans. Native compatibility must be verified with the matching OpenMS build, including concurrent native instances.

## Replay plan: interleaved multi-FAIMS source

The V1 packet format already carries the per-spectrum FAIMS state. New producers
publish replay-plan.json before the simulator starts. In recorded-cv mode,
the C# consumer dispatches the chronological stream to separate persistent
native FLASHIda instances, one per recorded CV, with per-route effective
methods and log directories. The original method is not modified. Native
tracking descriptions are passed unmodified to ProcessScan; commands.tsv
adds a route-namespaced tracking_id plus native_tracking_id, replay_route,
source_faims_enabled, source_faims_cv and original_scan_number.

For native-cycle mode, the authored FAIMS method CV list must match the
selected source CVs and one shared native engine is used. A mismatch between
the next recorded CV and native requested survey CV fails; no spectrum is
relabeled, discarded or substituted. Both modes check expected per-CV counts
and publish replay-consumer.json only after successful processing/disposal.
Missing or incomplete replay plans are rejected before native initialization.

Recorded-CV replay does not reproduce shared adaptive CV selection or
cross-CV exclusion; it compares independent CV-specific native decisions
against the same observed MS1 timeline. Strict mode can fail for a recorded
schedule that differs from live native choices. The fake-engine Windows
tests establish routing and protocol behavior, not physical instrument
equivalence or multi-instance compatibility of every native DLL build.

The required manifest includes schema_version, mode, scan_count, source_groups, replay_groups and all_source_ms1. Optional requested_cv and max_scans may be null. The consumer validates source counts, scan limits, CV selection and completeness claims. Completion checks run before the consumer publishes its complete status. The completion receipt is written only after native disposal succeeds.

On fatal input failure, the consumer lets the active native operation finish but does not start further queued scans. The failed status is retained, and no completion receipt is emitted.
