namespace Refund.UIFields;

/// <summary>
/// Field attribute for HEALPix (Hierarchical Equal Area isoLatitude Pixelization) angular sampling order.
/// Renders as a specialized dropdown control for selecting angular sampling density in spherical distributions.
/// 
/// HEALPix is used in cryo-EM processing for efficient and uniform angular sampling on the sphere, 
/// particularly for defining the angular search space in classification and refinement jobs.
/// Each order halves the angular step, from 60° at order 0 (see <see cref="Angle"/>): 7.5° at order 3, the default for
/// initial alignment, and 1.875° at order 5, the standard for local searches.
/// 
/// Higher HEALPix orders provide finer angular sampling but increase computational requirements.
///
/// The UI value is the sampling after adaptive oversampling, as in the RELION GUI. RELION's command line takes the
/// order before oversampling, one lower, for both "healpix_order" and "auto_local_healpix_order"; the jobs convert
/// with <see cref="Refund.Utils.RelionSampling.ToCliHealpixOrder"/>. Order 0 (60°) has no RELION equivalent, so
/// RELION jobs set <see cref="MinOrder"/> to 1.
/// 
/// Used in two main contexts:
/// 1. Initial angular sampling ("healpix_order") - Controls the density of initial orientation search
/// 2. Local angular search threshold ("auto_local_healpix_order") - Determines when refinement 
///    transitions from global to local angular searches (typically at order 5/1.8° sampling)
/// </summary>
public class UiHealpix : UiFieldBase
{
    /// <summary>
    /// Gets the Blazor component type used to render this field (UiHealpixView)
    /// </summary>
    public override Type ViewType => typeof(UiHealpixView);

    /// <summary>
    /// Creates a new HEALPix order selection field with the specified properties
    /// </summary>
    /// <param name="cliName">Command-line argument name (e.g., "healpix_order" or "auto_local_healpix_order")</param>
    /// <param name="label">Display label in the UI (e.g., "Angular sampling" or "Local searches from angular sampling")</param>
    /// <param name="helpText">Optional tooltip text explaining HEALPix usage in this context</param>
    /// <param name="isAdvanced">Whether this is an advanced option (typically false as angular sampling is a critical parameter)</param>
    /// <summary>
    /// Coarsest order offered in the dropdown. RELION jobs set this to 1, as RELION has no 60° sampling.
    /// </summary>
    public int MinOrder { get; init; } = 0;

    public UiHealpix(string cliName, string label, string helpText = "", bool isAdvanced = false)
        : base(cliName, label, helpText, isAdvanced)
    {
    }

    /// <summary>The finest order offered.</summary>
    public int MaxOrder { get; init; } = 9;

    /// <summary>The angular step of a HEALPix order: 60° halved per order, "7.5°".</summary>
    public static string Angle(int order) => $"{60m / (1 << order):0.###}°";
}