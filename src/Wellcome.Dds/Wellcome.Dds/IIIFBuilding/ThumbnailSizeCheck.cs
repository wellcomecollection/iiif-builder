#nullable enable
using System;
using System.Collections.Generic;

namespace Wellcome.Dds.IIIFBuilding
{
    /// <summary>
    /// The thumbnail sizes the DDS predicted for one manifestation's images, compared with the sizes the DLCS
    /// (Appetiser) actually made. Made when a Manifest is built with Dds:UseDlcsForThumbSizes on, and by the
    /// dashboard's live check. Remove the build-time record with that setting; the live check can stay.
    /// </summary>
    public class ThumbnailSizeCheck
    {
        public const string SourceBuild = "build";
        public const string SourceLive = "live";

        /// <summary>
        /// The most differences a check keeps in full; the counts are always complete.
        /// </summary>
        public const int MaxDifferences = 25;

        public string Manifestation { get; set; } = null!;

        public DateTime Checked { get; set; }

        /// <summary>
        /// <see cref="SourceBuild"/> or <see cref="SourceLive"/>
        /// </summary>
        public string Source { get; set; } = SourceBuild;

        /// <summary>
        /// Images in the DDS Manifest that have a thumbnail service.
        /// </summary>
        public int Images { get; set; }

        /// <summary>
        /// Images where the DLCS made the predicted number of thumbnails, but at least one is a different size.
        /// At build time these are corrected in the Manifest, unless <see cref="Corrected"/> is false.
        /// </summary>
        public int SizesDiffer { get; set; }

        /// <summary>
        /// Images where the DLCS made a different number of thumbnails from the prediction. At build time these are
        /// corrected in the Manifest too, unless <see cref="Corrected"/> is false.
        /// </summary>
        public int CountsDiffer { get; set; }

        /// <summary>
        /// Images that could not be compared: the DLCS had no thumbnail service for them, or a different image at
        /// that position, or the whole DLCS Manifest could not be loaded.
        /// </summary>
        public int Unmatched { get; set; }

        /// <summary>
        /// At build time, whether the DLCS sizes were written into the Manifest for the images that differ, in
        /// sizes or in number. The builder does this only when every image could be matched.
        /// </summary>
        public bool Corrected { get; set; }

        public List<ThumbnailSizeDifference> Differences { get; set; } = new();

        public List<string> Problems { get; set; } = new();

        public bool HasDifferences => SizesDiffer > 0 || CountsDiffer > 0 || Unmatched > 0;
    }

    public class ThumbnailSizeDifference
    {
        public int Index { get; set; }

        public string Asset { get; set; } = null!;

        /// <summary>
        /// True when the number of sizes differs, false when the count matches but sizes differ.
        /// </summary>
        public bool CountDiffers { get; set; }

        /// <summary>
        /// Predicted sizes, smallest first, as "w,h w,h ..."
        /// </summary>
        public string Expected { get; set; } = "";

        /// <summary>
        /// Sizes the DLCS made, smallest first, as "w,h w,h ..."
        /// </summary>
        public string Actual { get; set; } = "";
    }
}
