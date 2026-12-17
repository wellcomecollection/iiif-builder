using System;
using System.Collections.Generic;
using System.Linq;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation;

namespace Wellcome.Dds.Dashboard.Models
{
    /// <summary>
    /// Thumbnail size checks recorded at build over recent days: totals by day, and the checks that found
    /// differences.
    /// </summary>
    public class ThumbSizesModel
    {
        public int Days { get; set; }

        public bool Truncated { get; set; }

        public List<ThumbSizesDay> ByDay { get; set; } = new();

        public List<ThumbnailSizeCheckListing> WithDifferences { get; set; } = new();

        public int MaxListed { get; set; }

        /// <summary>
        /// The form of each listed manifestation's identifier that is safe in a dashboard URL path.
        /// </summary>
        public Dictionary<string, string> PathIds { get; set; } = new();

        public string PathId(string manifestation) =>
            PathIds.TryGetValue(manifestation, out var pathId) ? pathId : manifestation;

        public static ThumbSizesModel From(int days, List<ThumbnailSizeCheckListing> listings, bool truncated, int maxListed)
        {
            return new ThumbSizesModel
            {
                Days = days,
                Truncated = truncated,
                MaxListed = maxListed,
                ByDay = listings
                    .GroupBy(l => l.Checked.Date)
                    .OrderByDescending(g => g.Key)
                    .Select(g => new ThumbSizesDay
                    {
                        Day = g.Key,
                        Checks = g.Count(),
                        ChecksWithDifferences = g.Count(l => l.HasDifferences),
                        Images = g.Sum(l => l.Images),
                        SizesDiffer = g.Sum(l => l.SizesDiffer),
                        CountsDiffer = g.Sum(l => l.CountsDiffer),
                        Unmatched = g.Sum(l => l.Unmatched)
                    })
                    .ToList(),
                WithDifferences = listings
                    .Where(l => l.HasDifferences)
                    .OrderByDescending(l => l.Checked)
                    .Take(maxListed)
                    .ToList()
            };
        }
    }

    public class ThumbSizesDay
    {
        public DateTime Day { get; set; }
        public int Checks { get; set; }
        public int ChecksWithDifferences { get; set; }
        public int Images { get; set; }
        public int SizesDiffer { get; set; }
        public int CountsDiffer { get; set; }
        public int Unmatched { get; set; }

        /// <summary>
        /// Images whose thumbnails were not as predicted, of those checked.
        /// </summary>
        public double DifferentRate => Images == 0 ? 0 : (double)(SizesDiffer + CountsDiffer) / Images;
    }

    /// <summary>
    /// One manifestation: its latest check at build, and a live check made now.
    /// </summary>
    public class ThumbSizesCheckModel
    {
        public DdsIdentity DdsIdentifier { get; set; }
        public ThumbnailSizeCheck Live { get; set; }
        public string LiveError { get; set; }
        public ThumbnailSizeCheck Recorded { get; set; }
    }
}
