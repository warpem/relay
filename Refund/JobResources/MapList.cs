using System.Collections.ObjectModel;
using Refund.DataModel;

namespace Refund.JobResources
{
    /// <summary>
    /// Represents a collection of 3D volumetric maps, typically resulting from classification or
    /// multi-model refinement procedures. Each map in the collection represents a different
    /// structural class or state.
    /// </summary>
    public class MapList : Resource
    {
        /// <summary>
        /// The collection of Map resources, each representing a different 3D class or state.
        /// </summary>
        public readonly ReadOnlyCollection<Map> Maps;
        
        /// <summary>
        /// Path to a model file (typically in STAR format) containing metadata about the maps,
        /// such as class populations, angular distributions, or refinement parameters.
        /// </summary>
        public readonly string Model;
        
        /// <summary>
        /// Creates a new MapList resource containing multiple 3D maps and optional model metadata.
        /// </summary>
        /// <param name="maps">List of Map resources to include in this collection</param>
        /// <param name="model">Path to a model file with metadata about the maps</param>
        public MapList(List<Map> maps, string model = null)
        {
            Maps = maps.ToList().AsReadOnly();
            Model = model;
            ItemCount = Maps.Count;
        }

        /// <summary>One-based class ID of the map at an index; maps without one are numbered by position.</summary>
        public int ClassIdAt(int index) => Maps[index].ClassId ?? index + 1;

        public IReadOnlyList<int> ClassIds => Enumerable.Range(0, Maps.Count).Select(ClassIdAt).ToList();

        /// <summary>
        /// The maps a selection includes, each repeated as often as selected. The model file
        /// describes every class of the source, so the selection carries none.
        /// </summary>
        public MapList Select(ClassSelection selection) => new(Enumerable.Range(0, Maps.Count)
            .SelectMany(i => Enumerable.Repeat(Maps[i], selection.CountFor(ClassIdAt(i))))
            .ToList());

        /// <summary>
        /// Returns a collection of all downloadable resources from all maps in the collection.
        /// </summary>
        /// <returns>Flattened collection of downloadable resources from all contained maps</returns>
        public override IEnumerable<Downloadable> GetDownloadables()
        {
            var result = Maps.SelectMany((map, index) => map.GetDownloadables().Select(d =>
            {
                int? classId = map.ClassId ?? (Maps.Count > 1 ? index + 1 : null);
                return classId.HasValue
                    ? new Downloadable($"Class {classId}: {d.Name}", d.Description, d.ServerPath, d.VisualizationPath)
                    : d;
            })).ToList();
            if (!string.IsNullOrEmpty(Model))
                result.Add(new Downloadable("Model Metadata", "STAR file containing metadata about the maps", Model));
            
            return result;
        }
    }
}
