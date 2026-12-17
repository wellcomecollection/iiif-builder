using System;
using System.Collections.Generic;
using System.Linq;

namespace Wellcome.Dds
{
    /// <summary>
    /// The two identifiers of a Manifestation that say where it is served: its own, and its package's.
    /// A single-volume item has the same value for both. The volumes, issues or copies of a multi-part item
    /// each have their own Manifestation identifier, and share the package identifier, which is where the
    /// item's Collection is served.
    /// </summary>
    public record ManifestationKey(string ManifestationIdentifier, string PackageIdentifier);

    public static class ManifestationRedirect
    {
        /// <summary>
        /// Where a request for an identifier with nothing in storage should go, given the Manifestations that
        /// carry that identifier in some form (as their own identifier, their work id or a CALM reference).
        ///
        /// - None: null; the DDS's records do not know it.
        /// - One of them is the identifier itself: the identifier, which the caller treats as not found.
        /// - One: its Manifest.
        /// - Several, all in one package (the volumes or issues of one work, asked for by work id): the
        ///   package's Collection, not one of its volumes.
        /// - Several packages: null, as the records alone cannot say which is meant.
        /// </summary>
        public static string? TargetFor(string identifier, IReadOnlyCollection<ManifestationKey> matches)
        {
            if (matches.Count == 0)
            {
                return null;
            }
            if (matches.Any(m => m.ManifestationIdentifier == identifier))
            {
                return identifier;
            }
            if (matches.Count == 1)
            {
                return matches.First().ManifestationIdentifier;
            }
            var packages = matches.Select(m => m.PackageIdentifier).Distinct().ToList();
            return packages.Count == 1 ? packages[0] : null;
        }
    }
}
