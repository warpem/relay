# Beam integration

Particle import accepts RELION STAR or CryoSPARC `.cs` metadata. For CryoSPARC,
select the primary `.cs` file, the original project directory, and up to five
optional passthrough files using separate `.cs` file pickers. RELION has its own
`.star` picker and an optional project directory (defaults to the STAR file's
directory). Relay submits `beam import --absolute-paths --check-stacks` for
either format to a CPU cluster queue requiring the `beam` and `cpu` modules.
After completion, Relay collects the STAR metadata and generates particle
previews. Pixel data are referenced in place. Extraction coordinates retain
the original micrograph frame and remain separate from alignment shifts.

Beam is needed on the import/refinement compute nodes; the Relay server does
not launch Beam. Queue submission templates must load `ml beam` for jobs
requiring that module. The server still needs Bakery for result visualization
and access to the shared inputs/results. Refinement queues need Beam and its
native CPU/CUDA backend. The refinement job requests the `beam` software module
and either `gpu` or `cpu`; configure queue submission templates accordingly. GPU
refinement requests one GPU and uses its scheduler-visible `cuda:0` device.

`BeamRefine3D` accepts one or more particle resources, one starting reference,
and an optional mask. Global refinement uses Beam's automatic masks when no
mask is connected. Local refinement requires existing particle poses and a
mask. A connected mask disables automatic starting-reference symmetry alignment
so it remains in the same frame as the reference.

The normal controls cover symmetry, initial low-pass, particle diameter,
global/local search ranges, regularization, optional CTF fitting, CPU workers,
and host memory. Advanced fields cover local priors/pivot/recentering,
denoising bandwidth, Ewald hand, magnification fitting, batch size, scratch,
and additional CLI arguments. Hidden dependent fields are omitted from the
command. Custom arguments override scientific defaults; resource allocation,
input/output connections, and the project root remain owned by Relay.

Beam writes into `<job>/beam/itNNN/run_itNNN_*`. Relay discovers complete
iterations during execution/finalization and saves iteration stdout, stderr,
map slices, FSC plots, orientation/sampling plots, and job cards in its own
results directory. Finished views read those files directly. FSC plots use
Beam's published resolution estimate and label its separate FSC curves.
Raw unfiltered half maps are exposed for downstream post-processing, alongside
the display map, particles, and refinement mask.

Beam's expanded view leads with left-aligned, width-capped orthoslices, followed by the 3D map
and quality plots. Bakery writes PNGs plus self-contained SVG siblings for the
slices, FSC, orientation and Fourier sampling figures. The adaptive `.svg`
contains light/dark CSS and embedded raster data; Relay sets the embedding
`color-scheme` from its selected theme, including manual overrides. Density
pixels and heatmap colors stay unchanged. `.light.svg` and `.dark.svg` contain
literal colors for stable downloads into other applications. Figures can be saved through the browser image context menu. Fixed-theme
variants and the original PNG remain available in the job outputs.
Job-card PNG/PDF generation is unchanged.

Directional FSC's 10–90% band and published directional range/cFAR are included
in the FSC figure when the CSV is present. Resolution titles retain two decimals
below 2 Å. A static history figure shows map/alignment resolution and particle
counts. CTF diagnostics become available after Beam publishes a
`restart_state.ctf_refined_iteration` baseline and a later iteration. Defocus
corrections are matched by unique particle UID (falling back to unique image
name), never by row position. Histograms include all matched particles; the
y axis is linear. Beam-tilt overviews include every group, using density bins
above 2,000 groups. Coefficient-index bars and the optics TSV export are omitted.
Beam now exports observed/fitted/residual odd/even phase MRCs and fit masks
for up to ten optics groups during integrated aberration fitting. Units and
Fourier sampling are recorded in MRC header labels. Relay does not yet render
these phase maps. Older jobs need another CTF fit to produce them; saved
Zernike coefficients cannot reconstruct the observed/residual fields.
All figures have adaptive and fixed-theme SVG exports. Display width caps map
10-point figure text to one UI em; narrow containers can shrink them. History is
5.5 × 3 inches, matching the 3-inch polar figure height without scaling its text.
Diagnostics version 2 regenerates older figures on collection/finalization.


Existing PNG-only jobs still display. Their SVGs are generated on the next
result collection or manual finalization; opening a view does not run Bakery.
For a standalone figure, the Bakery `fsc`, `map-orthoslice-atlas`, and
`orientation-and-fourier-sampling` commands accept `--svg` to add SVG siblings
alongside their requested PNG outputs. Supplying an `.svg` output filename also
writes the adaptive and two fixed SVGs. Both Relay and Bakery must be updated
together before collecting Beam results with this version.

Manual finalization accepts the last complete iteration after interruption and
generates any missing Relay visualizations. A job with no complete iteration
cannot be finalized. Resume is intentionally not supported.

## 3D classification particle schedules

Beam class3d exposes its particle schedule under Particle schedule:

| Relay option | CLI value |
| --- | --- |
| Quadratic ramp-up (default) | `--particle-schedule quadratic` |
| Step to full set | `--particle-schedule step` |
| Full set throughout | `--particle-schedule full` |

Subset schedules expose Initial particles (`--initial-particles`, default 100,000
across both halves) and Final full-set iterations (`--full-set-iterations`, default
3). Both fields are hidden and omitted for Full set throughout. Initial particles
must be at least four times the class count. A full-set iteration count covering
the whole run makes every iteration use all particles, matching Beam.

Dropdown labels use standard enum-member `[Display(Name = "...")]` annotations;
see [enum option labels](ui-enum-labels.md). Saved enum names and CLI values stay
unchanged.


## 3D classification without alignment

Class3d's Skip alignment switch passes `--skip-alignment` and uses the supplied
particle Euler angles and shifts for classification and reconstruction. Input
particles must advertise both angles and shifts. It supports image particles and
particle tilt stacks; tilt stacks still require their tilt-series metadata.
A connected mask is optional. Alignment mode, search ranges, local priors,
recentering, alignment candidates, symmetry-frame alignment and pose
marginalization temperature are hidden and omitted while this switch is enabled.
Saved search settings are preserved when alignment is re-enabled. Particle
diameter remains available for automatic masking.


## Progress logs

While a Beam job runs, Relay copies its stdout into one log per iteration and
its stderr into the error log on every maintenance tick, but only when a file's
length or write time changed. A tick that finds nothing new updates nothing, so
an idle job does not take the global lock, save its space or notify viewers each
second. Only the log of the iteration that grew is rewritten. Shared filesystems
can report a file's last write late, so the collection after a run (and manual
finalization) reads every log in full regardless.



## 3D principal components

`BeamPca3D` runs `beam pca3d` on one refined particle set, the consensus map of
the same refinement and its mask, all required; tilt stacks also need their
tilt-series metadata. Relay passes `--metadata-dir`, `--max-tilts` and the
particle diameter for tilt stacks only. The population density is off unless
the job asks for it (`--no-density`): its deconvolution weights each particle by
a delta-method noise that depends on the particle's own latent estimate, which
can collapse every particle onto one biased point. `--dry-run`, `--quiet` and
`--components` cannot be set through additional arguments. The editor shows the
cost of the chosen symmetry and components as a read-only line: G sites × K
components = D latent coordinates per particle, a per-view cost growing as
(1 + D)², how many particles the explorer can open and, once the connected
particle count is known and it reaches 1 GB, the host memory of the embedding's
latent covariances (8·N·D² float64 values at its peak, N capped by the maximum
particles). Validation refuses a host memory below that figure. A single-image
run caches every image at its working band, in the particle scratch directory
when one is set and otherwise in the system temporary directory; Beam streams
from the stacks when neither has room. Beam's own warnings appear above the
explorer once the run has finished, with a line of particle counts, the layout
and the phase timings.

### Results and their layout

There are no iterations: Beam writes every result into `<job>/beam/` when the
run ends, `summary.json` last. Beam refuses to start when any output it would
write already exists, or beside a density or component maps it would not write.
Every attempt therefore starts from an empty job folder: Relay resets the folder
before staging every attempt (BeamPca3D is not resumable), `--output` is always
`beam/`, and the cluster script's command line first removes
`beam/pca3d_*` and `beam/summary.json`, for schedulers that requeue the script
without Relay preparing it again. Once `summary.json` and the maps, mask, FSC
table, particle STAR and embedding exist, Relay reads the summary tolerantly
(missing keys are unknown; keys it does not use are ignored) and keeps the grid,
the point group and its operators, the latent layout, the run's own K, the
per-channel half-set FSC resolutions with Beam's resolved and band-limited
flags and the mask that measured each (its own automatic mask or the solvent
mask, with its share of the box, shown on the card's resolution badge), each
generator's closure statistics (rank, Gram, spectrum, cross-closure
overlap, masked energy, cross-site correlation), the warnings and the timings.
The density counts only when the summary says the run wrote it. The run's own K
and point group are used from then on, even if the job's fields are edited
afterwards. Results collected before Relay read their layout are read again from
`summary.json` once, before the explorer shows them or an export uses them.

The current Beam writes the generator-closure format: under a point group of G
operators h_g each particle has one row of D = G·K latents, site-major (column
g·K + k is generator k at site g), and its structure at latent z is
`S(z) = m + Σ_g h_g·(Σ_k z[g·K + k]·V_k)` with a symmetric mean m and K generator
maps V_k. Relabelling site w as site 1 reads column `table[g][w]·K + k` in place
of `g·K + k`, where `table[a][b]` is the index of h_a·h_b. Results of an older
Beam have a row per symmetry copy instead (an embedding `copy` array); there a
particle is its first copy, and nothing else changes from before. The output is
a `Pca3DModel`: the output folder, K, the point group, the format and layout,
the particles as pca3d wrote them (described like the input), the input
particles and their tilt-series metadata, for selecting particles by latent. pca3d
writes its results in its last seconds, and a shared filesystem can show them to
Relay later, so after the scheduler reports success Relay lists the output
folder for up to 90 s until every result is there. If they still are not, the
job fails instead of finishing without them, and finalizing it later collects
them.

The expanded view hands the finished run's file-API URLs, the layout and the
closure statistics to the browser in one call. The browser fetches the maps,
summary, embedding and density itself, so exploring does not involve
the server.

### Axes, sum axes and canonical selections

With G > 1 the explorer's axes are the D latent columns (`s{g}PC{k}`) and one sum
axis per generator, `u_k = (Σ_g χ_k(g)·z[g·K + k]) / √G`. χ_k is the generator's
sign character: the signs of its closure Gram when its closure rank is 1 and
those signs are a character of the group (χ(h_a·h_b) = χ(h_a)·χ(h_b)), else
+1 everywhere. A rank-1 generator whose signs form a character changes the
structure only through this sum, whether its sites move together (χ trivial,
the plain site sum `ΣPC{k}`) or oppositely (a signed sum `Σ±PC{k}`); a per-site
scatter of it shows noise, not cooperativity. (Beam's rank is approximate: a
rank-1 generator whose signs are not a character keeps the plain sum, which is
not then the only coordinate it moves along.) Selections and the export use the float rule `u = float32(Σ_g
χ(g)·float32 latent, in float64, g ascending / √G)`. Under relabelling w a sum
axis reads χ_k(w)·u_k, so plain sums are the same for every relabelling and
signed sums change sign.

Every eligible particle counts once per site relabelling, and its class under
relabelling w is the first selection containing its point under w. A selection on plain
sums only is invariant (the whole particle); a selection on any site axis or on a
signed sum is a site selection. Selections are canonical: their first site axis reads
site 1, which loses nothing (a pair (s_a, s_b) shows the points of (s_1, s_c)
with c = table[b][inverse[a]]) and puts the matched state at site 1 when rows
are re-posed. The explorer canonicalises restored drafts (negating a signed sum
axis' geometry where its character is −1 at the renumbered site), and the
server refuses non-canonical selections.

### Exports

Exporting the selections is the explorer's only call back to the server. The
explorer sends the frozen selections and filters with the counts it showed, the
results' stamp, the pose mode, the layout's sites and the sum axes' sign
characters; `DataManager.ExportPca3DSelection` checks them against the export
limits (32 selections, 128 vertices per lasso, 1,024 in all) and against the job's
own layout (sites, characters, canonical selections and counts consistent for the
pose mode), creates a `Pca3DSelect` job (shown in the graph, but not offered in
the add-job menu) connected to the Model output in the pca3d job's view and
folder, and queues it locally. The job stores the selection, the pose mode, the
sites and characters, the shown counts, the stamp and the length and write time
of the particle STAR and the embedding, and refuses to run once any of them
changed. It streams `pca3d_particles.star` and `pca3d_embedding.npz` together
in one pass in constant memory, applying the same membership rules as the
browser (`Pca3DGates.cs` and `Pca3DSymmetry.cs`, `pca3d-gates.js` and
`pca3d-layout.js`), and writes rows token for token, without the `bmPca3d*`
columns, with more than one selection setting `rlnClassNumber` to the selection number
(appended to Selected when the input has none).

- Re-posed copies (the default with symmetry): one Selected row per matching
  site relabelling w, an invariant selection's row at the first relabelling it owns.
  A row of w > 0 is re-posed so that site becomes site 1, `A' = A·h_wᵀ` with
  RELION's Euler conventions in double precision; a complete prior triple is
  re-posed the same way, partial priors are left out of Selected, origins and
  every other column are kept. Each image can appear up to G times: refine the
  rows without symmetry, and do not deduplicate them. Tilt-series rows of w > 0
  are new particles named `<name>/symN` (from `rlnTomoParticleName`, or
  `rlnTomoName/rlnTomoParticleId`); per-particle data keyed by the old names
  (RELION 5 per-particle motion, Warp/M trajectories) does not follow them and
  must be re-refined, which the dialog and the log say. A selection's reference map
  is the structure at the mean latent of its rows, the matched state.
- Keep original poses: one Selected row per matching particle at its original
  pose, classed by its lowest selection; a selection's reference map is the group average
  of its particles' mean structure, what a symmetric refinement of them
  converges to.

Complement holds the eligible particles without a row, with the input's
columns. Invalid particles, particles outside the signal scale or half filters and
later copies of older results are in neither output. Reference maps rotate each
site's share exactly for signed-permutation operators (as Beam does) and
trilinearly otherwise, never holding G·K rotated maps. `selection.json` records
the mode, layout, both sets of counts (rows and particles), re-posed rows and
the warnings; when Relay's counts differ from the explorer's, the job fails and
keeps no outputs. The outputs live in the export's folder and refer only to the
input's image stacks, so clearing the pca3d job leaves them usable. The expanded
view lists a result's exports to the explorer, which outlines those made on the
current results.
