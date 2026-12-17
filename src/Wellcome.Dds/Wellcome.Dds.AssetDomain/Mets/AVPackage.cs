using System.Linq;

namespace Wellcome.Dds.AssetDomain.Mets
{
    /// <summary>
    /// A Goobi package of audio or video can have more than one Manifestation, such as a video and its
    /// transcript (b16675630). The DDS does not publish these as a Collection of Manifests: it builds one
    /// Manifest, served under the package identifier, and nothing is served under the Manifestations' own
    /// identifiers. The IIIF builder and anything that links to the published Manifest must agree on this.
    /// </summary>
    public static class AVPackage
    {
        /// <summary>
        /// The METS types of the Manifestations that make a package an AV package.
        /// </summary>
        public static bool IsAVType(string? type) => type is "Video" or "Audio" or "Transcript";

        /// <summary>
        /// Whether this package is published as one Manifest under its own identifier, though it has
        /// several Manifestations.
        /// </summary>
        public static bool IsPublishedAsOneManifest(ICollection collection) =>
            collection.Manifestations is { Count: > 1 } manifestations &&
            manifestations.Any(m => IsAVType(m.Type));
    }
}
