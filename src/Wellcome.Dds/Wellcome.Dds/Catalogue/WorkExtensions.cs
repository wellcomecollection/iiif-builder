using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Utils;

namespace Wellcome.Dds.Catalogue
{
    public static class WorkExtensions
    {
        public static string? GetIdentifierByType(this Work work, string identifierTypeId)
        {
            var foundIdentifier = work.Identifiers?.SingleOrDefault(
                id => id.IdentifierType?.Id == identifierTypeId);
            return foundIdentifier?.Value;
        }
        
        // Real archives have fewer than 10 levels. This is so that bad data can't make an endless loop.
        private const int MaxAncestors = 50;

        /// <summary>
        /// Every level above this work, nearest first: the immediate parent is the first and the whole
        /// collection is the last. It makes no difference whether the catalogue API gives the levels as a
        /// flat list, as it does now, or nested, each in the PartOf of the one below, as it used to.
        /// </summary>
        public static List<Work> GetAncestors(this Work work)
        {
            var ancestors = new List<Work>();
            var level = work.PartOf;
            while (level.HasItems() && ancestors.Count < MaxAncestors)
            {
                ancestors.AddRange(level);
                // In a flat list the last entry is the top, and has no PartOf
                level = level.Last().PartOf;
            }
            return ancestors;
        }

        /// <summary>
        /// The immediate parent. A series that is only a title has no id, and is not a parent.
        /// </summary>
        public static string? GetParentId(this Work work)
        {
            return work.GetAncestors().FirstOrDefault(ancestor => ancestor.Id.HasText())?.Id;
        }
        
        
        public static List<Metadata> GetMetadata(this Work work, string identifier)
        {
            var metadataList = new List<Metadata>();
            foreach(Contributor c in work.Contributors.AnyItems())
            {
                if (c.Type.HasText() && c.Agent?.Label != null)
                {
                    metadataList.Add(new Metadata(identifier, c.Type, c.Agent.Label, c.Agent.Id));
                }
            }
            foreach (Classification c in work.Subjects.AnyItems())
            {
                if (c.Type.HasText() && c.Label != null)
                {
                    metadataList.Add(new Metadata(identifier, c.Type, c.Label, c.Id));
                }
            }
            foreach (Classification c in work.Genres.AnyItems())
            {
                if (c.Type.HasText() && c.Label != null)
                {
                    metadataList.Add(new Metadata(identifier, c.Type, c.Label, c.Id));
                }
            }
            foreach (var digcode in work.Identifiers.AnyItems().Where(id => id.IdentifierType?.Id == "wellcome-digcode"))
            {
                var dgLabel = DigitalCollectionsMap.GetFriendlyName(digcode.Value!);
                if (dgLabel == null)
                {
                    dgLabel = $"({digcode.Value})";
                }
                metadataList.Add(new Metadata(identifier, "Digitalcollection", dgLabel, digcode.Value));
            }
            var locationOfOriginal = work.Notes.AnyItems().FirstOrDefault(note => note.NoteType?.Id == "location-of-original");
            if (locationOfOriginal != null && locationOfOriginal.Contents.HasItems())
            {
                var location = locationOfOriginal.Contents[0];
                metadataList.Add(new Metadata(identifier, "Location", location, location));
            }
            return metadataList;
        }

        public static IEnumerable<string> GetNotes(this Work work, string noteType)
        {
            return work.Notes.AnyItems()
                .Where(n => n.NoteType?.Id == noteType)
                .SelectMany(n => n.Contents ?? Array.Empty<string>());
        }

        public static string[] GetSierraSystemBNumbers(this Work work)
        {
            var sierraIds = work.Identifiers.AnyItems().Where(
                    i => i.IdentifierType?.Id == "sierra-system-number");
            return sierraIds.Select(id => id.Value).OfType<string>().ToArray();
        }

        private static readonly Regex DigitalLocationRegex = new Regex(@"^.*\/(b[0-9x]{8})\/?", RegexOptions.IgnoreCase);
        
        public static string[] GetDigitisedBNumbers(this Work work)
        {
            var sierraSystemBNumbers = work.GetSierraSystemBNumbers();
            var iiifLocations = work.Items.AnyItems()
                .SelectMany(item => item.Locations.AnyItems())
                .Where(loc => loc.LocationType?.Id == "iiif-presentation")
                .ToList();
            if (iiifLocations.Any())
            {
                if (iiifLocations.Count == 1)
                {
                    var digBNum = sierraSystemBNumbers.SingleOrDefault(
                        bNumber => iiifLocations[0].Url!.Contains($"/{bNumber}"));
                    if (digBNum.HasText())
                    {
                        // simplest and happy path. There is one digital location and it's the Sierra system number.
                        return new[] {digBNum};
                    }
                }
                // This seems to be the case for videos?
                // Digital Location b number is not mentioned anywhere else in the Work.
                // Parse the b number out of the digital location; this has to work for old and new
                // https://wellcomelibrary.org/iiif/b16784613/manifest
                // https://iiif.wellcomecollection.org/presentation/b16784613
                var parsedDigitalBNumbers = new List<string>();
                foreach (var iiifLocation in iiifLocations)
                {
                    var m = DigitalLocationRegex.Match(iiifLocation.Url!);
                    if (m.Success)
                    {
                        parsedDigitalBNumbers.Add(m.Groups[1].Value);
                    }
                }

                return parsedDigitalBNumbers.ToArray();
            }

            return Array.Empty<string>();
        }

        /// <summary>
        /// Current (/presentation/{id}, /presentation/v2/{id}) and legacy (/iiif/{id}/manifest) forms.
        /// </summary>
        private static readonly Regex[] IiifLocationForms =
        {
            new Regex(@"/presentation/(?:v2/)?(.+?)/?$"),
            new Regex(@"/iiif/(.+?)/manifest/?$")
        };

        /// <summary>
        /// The preservation identifiers named by the work's iiif-presentation locations: the identifier
        /// segment of each IIIF Manifest or Collection URI, unescaped, in both current and legacy forms.
        /// </summary>
        public static IEnumerable<string> GetIiifPresentationIdentifiers(this Work work)
        {
            return work.Items.AnyItems()
                .SelectMany(item => item.Locations.AnyItems())
                .Where(loc => loc.LocationType?.Id == "iiif-presentation" && loc.Url.HasText())
                .Select(loc => IiifLocationForms.Select(form => form.Match(loc.Url!)).FirstOrDefault(m => m.Success))
                .Where(m => m != null)
                .Select(m => Uri.UnescapeDataString(m!.Groups[1].Value))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        public static bool HasIIIFDigitalLocation(this Work work)
        {
            var iiifLocations = work
                .Items?.Where(item => item.Locations.AnyItems().Any(
                    location => location.LocationType?.Id == "iiif-presentation"));
            return iiifLocations.HasItems();
        }

        public static bool? IsOnline(this Work work)
        {
            return work.Availabilities?.Any(a => a.Id == "online");
        }
    }
}