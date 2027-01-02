# Relay - Developer Guide

## Core Concepts

Relay is a platform for cryo-EM data processing workflows with these key components:

- **Job**: Processing operation with parameters, inputs, and outputs
- **Port**: Connection point on a job (input or output)
- **Edge**: Connection between ports for data flow
- **Resource**: Data flowing between jobs (e.g., images, volumes, coordinates)
- **Space**: Collection of jobs forming a workflow
- **View**: Visual arrangement of jobs in a space
- **Project**: Container for spaces

## Object Model

### Base Classes

#### RelayBase (`/Refund/DataModel/RelayBase.cs`)
- Base for all serializable objects
- Key methods: `WriteToJson()`, `ReadFromJson()`, `AdoptState()`, `ToJson()`
- Handles primitive types, arrays, vectors, and nested objects

#### Job (`/Refund/DataModel/Job.cs`)
- Core properties: `Id`, `DirectoryName`, `Alias`, `Status`, `PortsIn`, `PortsOut`
- Projected status follows the current execution attempt; only the execution coordinator controls its lifecycle
- Can fail or be aborted from any active state
- Key methods: `ValidateInputs()`, `Stage()`, `GetParents()/GetChildren()`

#### Port (`/Refund/DataModel/Port.cs`)
- Properties: `Job`, `ResourceType`, `Name`, `Alias`, `Edges`
- Subclasses: `PortIn` (with `MinItems/MaxItems`) and `PortOut` (with `ResourceDelegate`)

#### Edge (`/Refund/DataModel/Edge.cs`)
- Connects `PortOut` to `PortIn`
- Properties: `Id`, `Source`, `Target`, `Space`, `ClassSelection`
- Consumers read inputs through `edge.GetResource()` (or `PortIn.GetSingleResource`), never
  `edge.Source.GetResource()`: the edge applies its class selection (per-class map counts, or
  included particle classes staged by `ClassSelectionInputs`). Class lists come from
  `PortOut.GetClassIds()`, which multi-class producers make path-free via `ClassIdsDelegate` /
  `ClassMaps`; single-map inputs set `PortIn.SingleClassDelegate`.

#### Space (`/Refund/DataModel/Space.cs`)
- Properties: `Id`, `Project`, `RootDirectory`, `Jobs`, `Edges`, `Views`
- Key methods: `CreateJob()`, `CreateEdge()`, `GetRootJobs()`, `GetLeafJobs()`

#### Project (`/Refund/DataModel/Project.cs`)
- Properties: `Id`, `Alias`, `Owner`, `Members`, `Spaces`
- Key methods: `CreateSpace()`, `LoadSpaces()`, `AddMember()`

### ReadOnly Pattern

- Each model class has a read-only counterpart (`ReadOnlyJob`, `ReadOnlySpace`, etc.)
- Located in `/Refund/DataModel/ReadOnly/`
- Immutable wrappers exposing only getters
- Access through `AsReadOnly()` method on mutable objects
- Created via weak references to avoid memory leaks

### Job Implementation

- Abstract job types:
  - `RelionJob`: Base for RELION-based processing
  - `WarpToolsJob`: Base for WarpTools command jobs (`WarpToolsJobGpu` adds GPU worker pools)
- Job interfaces:
  - `ILocalJob`: Can run locally (`RunLocal()` method)
  - `IClusterJob`: Marker for command-based execution on a managed or external scheduler queue
- To implement a new job type:
  1. Create class inheriting from appropriate base
  2. Define input/output ports in constructor
  3. Implement required interface methods
  4. Register job type in `Job.Types` dictionary

## UI Field System

- Attribute-based parameter definition in `/Refund/UIFields/`
- Attach attributes to job properties: `[UiDecimal(label: "Resolution")]`
- Base class: `UiFieldBase` with properties `CliName`, `Label`, `HelpText`, etc.
- Field types: `UiBool`, `UiDecimal`, `UiPath`, `UiEnum`, `UiString`, etc.
- Views automatically generated based on property type

## Service Architecture

### Core Services

#### DataManager (`/Refund/Services/Core/DataManager/DataManager.cs`)
- Central hub for all data operations
- Provides CRUD operations for all model objects
- Emits events when data changes (use `Add()` to subscribe, `Unsubscribe()` to clean up)
- Manages project/user repositories and job queues

#### RelaySession (`/Refund/Services/Core/Session/RelaySession.cs`)
- Tracks current context (user, project, space, view, job)
- Handles navigation between different parts of the application
- Use `NavigateToAsync()` to change context

#### Authentication (`/Relay/Services/RelayAuthentication.cs`, `/Relay/Controllers/AuthenticationController.cs`)
- Native accounts sign in with passwords; SSO uses ASP.NET's OpenID Connect handler (code flow, PKCE, discovery)
- `SsoConfiguration` reads relay.json's `Sso` section (`Authority`, `ClientId`, `Scopes`)

### Job Queue System

- `ExecutionCoordinator`: Sole lifecycle authority; derives admission, reservations, and effects from durable attempts.
- `ExecutionRuntime`: Serializes state changes, persistence, projection, and asynchronous effect results.
- `QueueRepository`: Queue configuration and execution integration; queue membership comes from attempts.
- `LocalQueue`: Configuration for in-process `ILocalJob` execution.
- `ClusterQueue`: Templates and scheduler protocol; `Managed` uses a supervised host process.
- `Relay.Runner`: Standalone console project with only .NET runtime dependencies. Owns the
  control-pipe protocol and process supervision; `Refund` references it for the shared protocol
  and live process-group helpers. Build/publish puts `Relay.Runner.dll` beside Relay (no apphost);
  `ManagedExecutionHost.RunnerStartInfo` runs it with the dotnet host of Relay's own runtime.
- Managed admission is strict FIFO among dependency-ready attempts. Reruns create new attempts.
- Managed runners stop on ownership-channel EOF. Restart interrupts the old attempt and releases
  its reservation; do not adopt, probe, or kill saved PIDs, or block admission waiting for them.
  Numeric IDs can be reused. Instant cleanup and simultaneous owner/supervisor failure are outside
  this deliberately bounded restart contract. Graceful shutdown cancels the scheduled workers of the
  attempts Relay owns (local and managed) within its grace period; recovery cancels those it could not.
- Terminal execution outcomes map to Finished, Failed, Aborted, or Interrupted on the job.
- An attempt owns the ordered worker groups its job's `IPooledJob.WorkerGroups` define (one `Workers`
  group for single-pool jobs). Each group has its own queue, script, target, minimum, submission budget
  and backoff; the first group's minimum is at least 1 and later groups declare their own, which may be
  0. Finalization waits for every group. The job shows summed `Pool*` counters and one `PoolGroups`
  entry per group.
- Live resizing uses `DataManager.ResizeJobPool(user, job, size, group)` / MCP `resize_job_pool` (the
  group may be omitted when the job has one) and the queue card's Workers rows. Change only the running
  attempt's group target; preserve future-run parameters. Only a target above the group's peak raises
  its submission budget. Scale-down requests immediate cancellation and retains stopping workers until
  terminal evidence arrives. Workers ending within 10 minutes of starting spend the budget and back
  replacements off; longer-lived and preempted (Slurm PREEMPTED) ones give their submission back.
- See `docs/superpowers/specs/2026-09-06-unified-job-execution-design.md` for the contract and
  `docs/execution-review-2026-09-13.md` for review findings, corrections, and accepted boundaries.

## Distribution

- Three wheels, built from one checkout by `scripts/build-wheels.sh`: `relay-em` (MIT: Relay published
  framework-dependent without apphosts, the `relay` command in `Manager/src/relay_em`, Bakery), `warplib-cpu`
  (GPL-3.0, `Warp/scripts/build-warplib-wheel.sh`) and `elksharp` (EPL-2.0, `ElkSharp/scripts/build-wheel.sh`).
  Legal requires GPL binaries to stay out of non-GPL packages, so `packaging/strip_split_assemblies.py` removes
  everything only WarpLib/ElkSharp bring in; `ExternalAssemblies` (a module initializer) loads it from
  `RELAY_ASSEMBLY_PATH`, which the `relay` command sets. relay-em pins the other two exactly.
- Relay's settings: `appsettings.json` < `relay.json` (working directory = Relay's home) < environment < command
  line (`RelaySettings`). `Server` (address, port, certificate) and `--port` configure Kestrel (`ServerEndpoint`);
  `Sso` configures sign-in. With no accounts, `SetupLink` issues the first-account token and writes `setup-url`;
  Relay logs "Relay is ready" afterwards, which `relay start` waits for.
- Don't call Warp's native code (libNativeAcceleration) from Relay's process: installed Relay doesn't have it.

## Resource Types

Resources passed between jobs include:
- `Map`: 3D volume data with half-maps, masks, and FSC
- `MicrographSet`: Collection of 2D images
- `ParticleSet`: Extracted particles with coordinates
- `PositionSet`: 3D coordinates
- `TemplateSet`: Reference volumes for template matching
- `DataSetFs`/`DataSetTs`: From frames or tilt series

## Implementation Patterns

### Event System

The system uses a hierarchical event system with `GroupEvent<T>` and pattern-matching group names:

```csharp
// GroupName utility for creating standardized event group names
public static class GroupName
{
    public static string Job(int? projectId, int? spaceId, int? jobId)
    {
        // Format: "P{projectId}_S{spaceId}_J{jobId}" with "*" for wildcards
        return $"P{projectId?.ToString() ?? "*"}_S{spaceId?.ToString() ?? "*"}_J{jobId?.ToString() ?? "*"}";
    }
}
```

### Component Lifecycle

Components should follow this pattern for proper event handling:

```csharp
public partial class JobCard : ComponentBase, IDisposable
{
    [Inject] private DataManager DataManager { get; set; }
    [Parameter] public required ReadOnlyJob Job { get; set; }
    private ReadOnlyJob _job;
    
    // Track subscriptions for cleanup
    private readonly List<GroupEventSubscription> _subscriptions = new();
    
    protected override async Task OnParametersSetAsync()
    {
        if (Job != _job)
        {
            _job = Job;
            
            // Clean up existing subscriptions when job changes
            _subscriptions.UnsubscribeAndClear();
            
            if (_job != null)
            {
                // Subscribe to job-specific events with precise targeting
                _subscriptions.Add(DataManager.JobUpdated.Add(
                    GroupName.Job(_job.Space.Project.Id, _job.Space.Id, _job.Id),
                    async (_) => await InvokeAsync(StateHasChanged)));
                
                _subscriptions.Add(DataManager.JobDeleted.Add(
                    GroupName.Job(_job.Space.Project.Id, _job.Space.Id, _job.Id),
                    async (_) => Dispose()));
            }
        }
    }
    
    // Clean up all subscriptions
    public void Dispose()
    {
        _subscriptions.UnsubscribeAndClear();
    }
}
```

### Creating and Connecting Jobs

Creating jobs follows this multi-layered pattern:

```csharp
// UI Component level (e.g., ViewScreen.razor.cs)
private async Task HandleMenuTypeSelected(Type type)
{
    try
    {
        // Create template job with default state
        Job template = Activator.CreateInstance(type) as Job;
        template.Status = JobStatus.Building;

        // Create job through DataManager
        var newJob = await DataManager.CreateJob(
            Session.User,      // Current user
            Session.View,      // Current view
            template.TypeGuid,     // Job type GUID
            template           // Template with default values
        );
        
        // Open job editor for parameter configuration
        await JobEditor.SetJob(newJob);
    }
    catch (Exception exc)
    {
        ToastService.ShowError("Couldn't create job:\n" + exc.Message);
    }
}

// Connecting jobs via ports
private async Task HandlePortConnected((ReadOnlyPortOut portOut, ReadOnlyPortIn portIn) args)
{
    try
    {
        if (args.portOut.ResourceType != args.portIn.ResourceType)
            throw new Exception("Can't connect ports of different types");

        await DataManager.CreateEdge(Session.Space, args.portOut, args.portIn);
    }
    catch (Exception exc)
    {
        ToastService.ShowError("Couldn't connect job: " + exc.Message);
    }
}
```

### Queuing a Job for Execution

Use `DataManager.QueueLocalJob(user, job)` or `QueueClusterJob(user, job, queue)`.
Do not assign Waiting/Running/terminal statuses as a way to start or stop work. Admission and
lifecycle commands run under DataManager's command lock; execution callbacks write through
DataRepository's write lock and publish notifications without re-entering that command lock.
Parameter edits use `UpdateJobParameters`; general `UpdateJob` is for metadata and internal result
updates. Parameters, input connections, and consumed upstream files cannot change while owned.
A live session's settings change while owned only through its Apply command, under the same lock.

### Secure File Handling

```csharp
// From FileService.cs
public class FileService
{
    private readonly ConcurrentDictionary<string, string> _pathToHash = new();
    private readonly ConcurrentDictionary<string, string> _hashToPath = new();

    // Create secure URL from actual file path
    public string GetUrl(string filePath)
    {
        if(_pathToHash.TryGetValue(filePath, out var existingHash))
            return $"/api/file/{existingHash}";

        var newHash = GetHash(filePath);
        _pathToHash[filePath] = newHash;
        _hashToPath[newHash] = filePath;

        return $"/api/file/{newHash}";
    }

    // Retrieve file path from secure hash (for API controller)
    public bool TryGetPath(string hash, out string filePath) => 
        _hashToPath.TryGetValue(hash, out filePath);
}
```

## Domain-Specific Terms

| Term | Description |
|------|-------------|
| **CTF** | Contrast Transfer Function - describes microscope image formation |
| **FSC** | Fourier Shell Correlation - measures 3D reconstruction resolution |
| **Fs** | Frame Series - images collected from electron microscope |
| **Ts** | Tilt Series - images at different angles for tomography |
| **SNR** | Signal-to-Noise Ratio - measure of data quality |
