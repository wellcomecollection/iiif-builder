using System;
using System.Collections.Generic;
using System.Linq;
using IIIF.Presentation.V3;
using Utils;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.Catalogue;
using Range = IIIF.Presentation.V3.Range;

namespace Wellcome.Dds.Repositories.Presentation
{
    /// <summary>
    /// Some archive works are digitised as one flat run of images, although the catalogue describes the
    /// individual letters and papers as parts of the work. The only link between the two is the image
    /// file name: galton_3_2_1_10_0001.JP2 belongs to GALTON/3/2/1/10.
    ///
    /// This decides which part each file belongs to. It is one pass over the files, it makes no requests,
    /// and a work that doesn't follow the convention is an ordinary outcome, not an error.
    /// See docs/archive-substructure.md
    /// </summary>
    public class ArchiveSubstructure
    {
        /// <summary>One of the work's parts, with the files that belong to it, in sequence order</summary>
        public class PartFiles
        {
            public PartFiles(string key, Work part)
            {
                Key = key;
                Part = part;
            }

            /// <summary>The normalised reference number, e.g. galton_3_2_1_10. Safe to use in a URI.</summary>
            public string Key { get; }
            public Work Part { get; }
            public List<string> StorageIdentifiers { get; } = new();
        }

        private const string UninformativeMetsLabel = "Letter";

        private ArchiveSubstructure(List<PartFiles>? parts, string? reason)
        {
            Parts = parts ?? new List<PartFiles>();
            Reason = reason;
        }

        /// <summary>The parts that have files, in catalogue order. Empty if there was no match.</summary>
        public List<PartFiles> Parts { get; }

        /// <summary>Why there was no match; null if there was one</summary>
        public string? Reason { get; }

        private static ArchiveSubstructure NoMatch(string reason) => new(null, reason);

        /// <summary>
        /// Is this work in one of the collections (e.g., GALTON) that the feature is turned on for?
        /// </summary>
        public static bool AppliesTo(Work work, string[] collections)
        {
            if (!work.ReferenceNumber.HasText() || !work.Parts.HasItems()) return false;
            var collection = work.ReferenceNumber.Split('/')[0].Trim();
            return collections.Any(c => c.Trim().Equals(collection, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// METS Ranges are kept, unless they say nothing more than "Letter".
        /// </summary>
        public static bool CanReplace(List<Range>? metsRanges)
        {
            return !metsRanges.HasItems() || metsRanges.All(r =>
                r.Label?.Count == 1
                && r.Label.Values.Single() is { Count: 1 } labels
                && labels[0] == UninformativeMetsLabel
                && !r.Items.AnyItems().OfType<Range>().Any());
        }

        /// <summary>
        /// All or nothing: every file must belong to one of the work's parts, or to the work itself,
        /// and at least two parts must have files.
        /// </summary>
        public static ArchiveSubstructure Match(Work work, IManifestation metsManifestation)
        {
            var partsByKey = new Dictionary<string, PartFiles>();
            var partsInOrder = new List<PartFiles>();
            foreach (var part in work.Parts.AnyItems())
            {
                var key = Normalise(part.ReferenceNumber);
                if (key.Length == 0) continue;
                var partFiles = new PartFiles(key, part);
                if (!partsByKey.TryAdd(key, partFiles))
                {
                    return NoMatch($"more than one part has the reference number {part.ReferenceNumber}");
                }
                partsInOrder.Add(partFiles);
            }
            if (partsInOrder.Count == 0)
            {
                return NoMatch("no part has a reference number");
            }

            var workKey = Normalise(work.ReferenceNumber);
            foreach (var file in metsManifestation.Sequence.AnyItems())
            {
                var key = GetKeyFromFileName(file.StorageIdentifier, metsManifestation.Identifier?.ToString());
                if (partsByKey.TryGetValue(key, out var partFiles))
                {
                    partFiles.StorageIdentifiers.Add(file.StorageIdentifier!);
                }
                else if (key.Length == 0 || key != workKey)
                {
                    return NoMatch($"{file.StorageIdentifier} does not belong to any part");
                }
            }

            var partsWithFiles = partsInOrder.Where(p => p.StorageIdentifiers.Count > 0).ToList();
            return partsWithFiles.Count < 2
                ? NoMatch($"{partsWithFiles.Count} of {partsInOrder.Count} parts have files")
                : new ArchiveSubstructure(partsWithFiles, null);
        }

        /// <summary>
        /// b20619972_galton_01_01_09_05_01_0001.JP2 => galton_1_1_9_5_1
        /// The last segment is the page, and is not always a number (0033a).
        /// </summary>
        private static string GetKeyFromFileName(string? storageIdentifier, string? manifestationIdentifier)
        {
            if (!storageIdentifier.HasText()) return string.Empty;
            var name = storageIdentifier;
            if (manifestationIdentifier.HasText()
                && name.StartsWith(manifestationIdentifier + "_", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(manifestationIdentifier.Length + 1);
            }
            var pageSeparator = name.LastIndexOf('_');
            return pageSeparator > 0 ? Normalise(name.Substring(0, pageSeparator)) : string.Empty;
        }

        /// <summary>
        /// GALTON/1/1/9/5/1 and galton_01_01_09_05_01 => galton_1_1_9_5_1
        /// </summary>
        private static string Normalise(string? s)
        {
            if (!s.HasText()) return string.Empty;
            var separated = new string(s.ToLowerInvariant()
                .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
            var segments = separated.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => segment.TrimStart('0'))
                .Select(segment => segment.Length == 0 ? "0" : segment);
            return string.Join('_', segments);
        }
    }
}
