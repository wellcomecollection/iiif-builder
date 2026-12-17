using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IIIF.Presentation;
using IIIF.Presentation.V2;
using IIIF.Presentation.V2.Strings;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Strings;
using IIIF.Serialisation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement.Mvc;
using Newtonsoft.Json.Linq;
using Utils;
using Utils.Web;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories;
using Wellcome.Dds.Repositories.Presentation;
using Wellcome.Dds.Repositories.Presentation.V2;
using Wellcome.Dds.Server.Conneg;
using Collection = IIIF.Presentation.V3.Collection;
using Manifest = IIIF.Presentation.V3.Manifest;
using Version = IIIF.Presentation.Version;

namespace Wellcome.Dds.Server.Controllers
{
    /// <summary>
    /// Mostly now just a Proxy to S3 resources made by WorkflowProcessor.
    /// </summary>
    [FeatureGate(FeatureFlags.PresentationServices)]
    [Route("[controller]")]
    [ApiController]
    public class PresentationController : ControllerBase
    {
        /// <summary>
        /// Canvases (and their annotation pages/annotations) and ranges are minted below a manifest's id but
        /// are never served on their own. Crawlers that blindly follow every JSON-LD id would otherwise send
        /// each one through identity resolution, storage and the database before getting a 404.
        /// The manifest part may contain slashes (born-digital ids do), and so may range ids (born-digital
        /// ranges are folder paths), but asset and annotation ids may not, and the canvas tail must match
        /// exactly what UriPatterns mints. Case and a trailing slash are ignored, as identity resolution
        /// ignores them too.
        /// </summary>
        private static readonly Regex NonDereferenceableResource = new(
            @"^.+/(canvases/[^/]+(/painting(/anno)?|/supplementing(/[^/]+)?|/classifying(/[^/]+)?)?|ranges/.+)/?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// A multi-copy work whose copies have more than one volume gets a Collection per copy, minted as
        /// "{work collection id}-copy-{n}" (MultiCopyState). Copy Collections are only stored embedded in the
        /// work's Collection, so they are served by extracting them from it. Multi-copy works are always
        /// b-numbers, which have no hyphens or slashes.
        /// </summary>
        private static readonly Regex CopyCollection = new(
            @"^(?<parent>[^/]+)-copy-(?<copy>\d+)/?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly DdsOptions ddsOptions;
        private readonly Helpers helpers;
        private readonly UriPatterns uriPatterns;
        private readonly DdsContext ddsContext;
        private readonly IIIIFBuilder iiifBuilder;
        private readonly ICatalogue catalogue;
        private readonly LinkRewriter linkRewriter;
        private readonly ILogger<PresentationController> logger;
        private readonly IIdentityService identityService;

        public PresentationController(
            ILogger<PresentationController> logger,
            IOptions<DdsOptions> options,
            Helpers helpers,
            UriPatterns uriPatterns,
            DdsContext ddsContext,
            IIIIFBuilder iiifBuilder,
            ICatalogue catalogue,
            LinkRewriter linkRewriter,
            IIdentityService identityService
            )
        {
            this.logger = logger;
            ddsOptions = options.Value;
            this.helpers = helpers;
            this.uriPatterns = uriPatterns;
            this.ddsContext = ddsContext;
            this.iiifBuilder = iiifBuilder;
            this.catalogue = catalogue;
            this.linkRewriter = linkRewriter;
            this.identityService = identityService;
        }

        /// <summary>
        /// The canonical route for IIIF Manifests and Collections. Supports content negotiation.
        /// </summary>
        [HttpGet("{*id}")] 
        public Task<IActionResult> Index(string id) => ServePresentation(id, pathVersion: null);

        /// <summary>
        /// Non conneg explicit path for IIIF 2.1
        /// </summary>
        [HttpGet("v2/{*id}")]
        public Task<IActionResult> V2(string id) => ServePresentation(id, Version.V2);

        /// <summary>
        /// Non conneg explicit path for IIIF 3.0
        /// </summary>
        [HttpGet("v3/{*id}")]
        public Task<IActionResult> V3(string id) => ServePresentation(id, Version.V3);

        /// <summary>
        /// Serve a stored Manifest or Collection, on the canonical path (pathVersion null) or an explicit
        /// version path. All three behave the same way, except that a redirect stays on the path it came from:
        /// - an identifier in another form (casing, a b-number without its check digit) redirects to the
        ///   stored form;
        /// - an identifier with nothing stored under it, but that names a Manifest or Collection some other
        ///   way (a work id, a CALM reference, an archive reference in other casing), redirects to it;
        /// - anything else is a 404.
        ///
        /// On a version path, a request whose exact path is stored is served without looking at the
        /// identifier at all, as it always has been; only a miss goes further.
        /// </summary>
        private async Task<IActionResult> ServePresentation(string id, Version? pathVersion)
        {
            logger.LogDebug("IIIF Resource request for {id} on {pathVersion} path", id?.LogSafe(), pathVersion?.ToString() ?? "canonical");
            if (string.IsNullOrEmpty(id))
            {
                return NotFound();
            }
            if (NonDereferenceableResource.IsMatch(id))
            {
                // Let the CDN absorb repeat crawls; CDN-only, so a rebuild's invalidation clears it everywhere
                Response.CdnCacheForDays(30);
                return NotFound($"Not a dereferenceable resource: {id}");
            }

            // The version to serve: the path's, or else the one asked for, defaulting to IIIF 3
            var version = pathVersion ??
                (Request.GetTypedHeaders().Accept.GetIIIFPresentationType(Version.V3) == Version.V2 ? Version.V2 : Version.V3);
            if (CopyCollection.IsMatch(id))
            {
                return await ServeCopyCollection(id, version);
            }

            if (pathVersion != null)
            {
                var stored = await ServeFromStorage(id, version);
                if (stored != null)
                {
                    return stored;
                }
            }

            DdsIdentity ddsId;
            try
            {
                ddsId = identityService.GetIdentity(id);
            }
            catch (FormatException)
            {
                return NotFound($"Not a valid identifier: {id}");
            }
            var redirect = RequiredRedirect(ddsId, id,
                normalised => linkRewriter.TransformIdentifier(PresentationUri(normalised, pathVersion)));
            if (redirect != null)
            {
                logger.LogDebug("{id} required redirect to {redirect}", id.LogSafe(), redirect.LogSafe());
                return Redirect(redirect);
            }

            if (pathVersion == null)
            {
                var stored = await ServeFromStorage(ddsId.Value, version);
                if (stored != null)
                {
                    return stored;
                }
            }

            logger.LogInformation("{ddsId} does not exist in storage for {version}", ddsId.Value.LogSafe(), version);
            return await HandleMissingPresentationResource(ddsId, pathVersion);
        }

        /// <summary>
        /// Nothing is stored for this identifier. It may name a Manifest or Collection another way, such as by
        /// its work id: first ask the DDS's own records, and then the catalogue. A redirect stays on the path
        /// the request came in on.
        /// </summary>
        private async Task<IActionResult> HandleMissingPresentationResource(DdsIdentity ddsId, Version? pathVersion)
        {
            var id = ddsId.Value;
            List<ManifestationKey> matches;
            try
            {
                matches = ddsContext.GetManifestationKeysByAnyIdentifier(id);
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
            {
                // As for the catalogue below: a failure to find an alternative to what was asked for is still a 404
                logger.LogWarning(ex, "Could not look up {id} in the manifestations table, so return 404", id.LogSafe());
                return NotFound();
            }
            var target = ManifestationRedirect.TargetFor(id, matches);
            if (target != null)
            {
                if (target == id)
                {
                    logger.LogInformation("Returning 404: {id} is a known Manifestation with nothing in storage", id.LogSafe());
                    return NotFound();
                }
                logger.LogInformation("{id} names {target}; RedirectPermanent", id.LogSafe(), target.LogSafe());
                return RedirectPermanent(PresentationUri(target, pathVersion));
            }

            return await RedirectFromCatalogue(ddsId, pathVersion);
        }

        /// <summary>
        /// The last resort for a presentation path with nothing in storage: ask the catalogue for a work with this
        /// identifier. A work with a IIIF location redirects to the Manifest or Collection it names. An archive
        /// node without one redirects to its archive Collection: someone has likely hacked back the URL path.
        /// Any other work, such as a book that has not been digitised, is a 404, as is a catalogue that does not
        /// answer: the request was for something not stored, so a failure to find an alternative is still a 404.
        /// </summary>
        [NonAction]
        public async Task<IActionResult> RedirectFromCatalogue(DdsIdentity ddsId, Version? pathVersion)
        {
            Work work;
            try
            {
                work = await catalogue.GetWorkByOtherIdentifier(ddsId.Value);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "The catalogue did not answer for {id}, so return 404", ddsId.Value.LogSafe());
                return NotFound();
            }
            if (work == null)
            {
                return NotFound();
            }
            if (work.HasIIIFDigitalLocation())
            {
                var target = ManifestTarget(work, ddsId.Value);
                if (target == null)
                {
                    logger.LogInformation("Has digital location but can't get a Manifest identifier for {id}, return 404", ddsId.Value.LogSafe());
                    return NotFound();
                }
                if (target == ddsId)
                {
                    // It is what was asked for, and nothing is stored for it: redirecting would be a loop
                    logger.LogDebug("{ddsId} is its own Manifest identifier, so return 404", ddsId.Value.LogSafe());
                    return NotFound();
                }
                return Redirect(PresentationUri(target.Value, pathVersion));
            }

            if (!work.ReferenceNumber.HasText())
            {
                logger.LogDebug("{id} is work {workId}, which has neither a IIIF location nor a reference number, so return 404", ddsId.Value.LogSafe(), work.Id.LogSafe());
                return NotFound();
            }
            var archiveCollection = Versioned(uriPatterns.CollectionForAggregation("archives", work.ReferenceNumber), pathVersion);
            logger.LogDebug("{id} is an archive node without a Manifest, so redirect to {archiveCollection}", ddsId.Value.LogSafe(), archiveCollection.LogSafe());
            return Redirect(archiveCollection);
        }

        /// <summary>
        /// The URI of the Manifest or Collection with this identifier, on the canonical path or a version path.
        /// </summary>
        private string PresentationUri(string identifier, Version? pathVersion) =>
            Versioned(uriPatterns.Manifest(PathEscaped(identifier)), pathVersion);

        /// <summary>
        /// An identifier made safe for the path of a redirect's Location header. The characters RFC 3986 allows
        /// in a path segment, and the slashes between segments, are kept as they are, so every identifier
        /// published today is unchanged; anything else (non-ASCII, controls, spaces, %) is percent-encoded as UTF-8.
        /// Without this, a request such as /presentation/v3/a_%C3%A9 makes a header Kestrel refuses: a 500.
        /// </summary>
        public static string PathEscaped(string identifier)
        {
            var escaped = new System.Text.StringBuilder(identifier.Length);
            foreach (var rune in identifier.EnumerateRunes())
            {
                if (rune.IsAscii && IsPathChar((char)rune.Value))
                {
                    escaped.Append((char)rune.Value);
                    continue;
                }
                Span<byte> utf8 = stackalloc byte[4];
                var length = rune.EncodeToUtf8(utf8);
                for (var i = 0; i < length; i++)
                {
                    escaped.Append('%').Append(utf8[i].ToString("X2"));
                }
            }
            return escaped.ToString();
        }

        // RFC 3986 pchar (unreserved, sub-delims, ':' and '@'), plus '/' between segments; '%' is always encoded
        private static bool IsPathChar(char c) =>
            char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,;=:@/".IndexOf(c) >= 0;

        private static string Versioned(string presentationUri, Version? pathVersion) => pathVersion switch
        {
            Version.V2 => presentationUri.AsV2(),
            Version.V3 => presentationUri.AsV3(),
            _ => presentationUri
        };

        /// <summary>
        /// The stored Manifest or Collection, or null if nothing is stored under this identifier.
        /// </summary>
        private async Task<IActionResult> ServeFromStorage(string id, Version version)
        {
            var path = $"{(version == Version.V2 ? "v2" : "v3")}/{id}";
            var contentType = version == Version.V2 ? IIIFPresentation.ContentTypes.V2 : IIIFPresentation.ContentTypes.V3;
            logger.LogDebug("Serving IIIF Content for {path}", path.LogSafe());
            return await helpers.TryServeIIIFContent(ddsOptions.PresentationContainer, path, contentType, this);
        }

        /// <summary>
        /// Serve a copy Collection (see <see cref="CopyCollection"/>) by extracting it from its work's stored
        /// Collection: from "items" in IIIF 3, where it gains a "partOf" pointing back to the work, or from
        /// "collections" in IIIF 2, where it already has "within". It takes the work's "@context".
        /// </summary>
        private async Task<IActionResult> ServeCopyCollection(string id, Version version)
        {
            var match = CopyCollection.Match(id);
            DdsIdentity parentId;
            try
            {
                parentId = identityService.GetIdentity(match.Groups["parent"].Value);
            }
            catch (FormatException)
            {
                return NotFound($"Not a valid identifier: {id}");
            }

            var isV2 = version == Version.V2;
            var parent = await helpers.LoadAsJson(ddsOptions.PresentationContainer, $"{(isV2 ? "v2" : "v3")}/{parentId}");
            if (parent == null)
            {
                return NotFound($"No IIIF resource found for {id}");
            }

            // Compare on the last path segment, so the stored domain doesn't matter
            var copySegment = $"/{parentId}-copy-{match.Groups["copy"].Value}";
            var idProperty = isV2 ? "@id" : "id";
            var copy = (parent[isV2 ? "collections" : "items"] as JArray)?
                .OfType<JObject>()
                .FirstOrDefault(item =>
                    item[idProperty]?.Value<string>()?.EndsWith(copySegment, StringComparison.OrdinalIgnoreCase) == true);
            if (copy == null)
            {
                return NotFound($"No IIIF resource found for {id}");
            }

            var result = new JObject { ["@context"] = parent["@context"]?.DeepClone() };
            foreach (var property in copy.Properties())
            {
                result[property.Name] = property.Value.DeepClone();
            }
            if (!isV2 && result["partOf"] == null)
            {
                result["partOf"] = new JArray(new JObject
                {
                    ["id"] = parent["id"]?.DeepClone(),
                    ["type"] = "Collection",
                    ["label"] = parent["label"]?.DeepClone()
                });
            }

            return CollectionContent(result.ToString(Newtonsoft.Json.Formatting.Indented),
                isV2 ? IIIFPresentation.ContentTypes.V2 : IIIFPresentation.ContentTypes.V3);
        }

        private IActionResult CollectionContent(IIIF.Presentation.V3.Collection coll)
        {
            logger.LogDebug("Returning V3 CollectionContent for {collectionId}", coll.Id);
            return CollectionContent(coll.AsJson(), IIIFPresentation.ContentTypes.V3);
        }
        
        private IActionResult CollectionContent(IIIF.Presentation.V2.Collection coll)
        {
            logger.LogDebug("Returning V2 CollectionContent for {collectionId}", coll.Id);
            return CollectionContent(coll.AsJson(), IIIFPresentation.ContentTypes.V2);
        }

        private IActionResult CollectionContent(string json, string contentType)
        {
            if (linkRewriter.RequiresRewriting())
            {
                return Content(linkRewriter.RewriteLinks(json), contentType);
            }
            return Content(json, contentType);
        }
        
        
        /// <summary>
        /// The root IIIF collection, IIIF 3.
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections")]
        [HttpGet("v3/collections")]
        public IActionResult TopLevelCollection()
        {
            logger.LogDebug("Request for V3 top level collection");
            var tlc = new Collection
            {
                Id = uriPatterns.CollectionForAggregation(),
                Label = new LanguageMap("en", "Wellcome Collection"),
                Items = new List<ICollectionItem>
                {
                    MakeAggregationCollection("subjects", "Works by subject"),
                    MakeAggregationCollection("genres", "Works by genre"),
                    MakeAggregationCollection("contributors", "Works by contributor"),
                    MakeAggregationCollection("digitalcollections", "Works by digital collection"),
                    MakeAggregationCollection("archives", "Archive collections")
                }
            };
            tlc.EnsurePresentation3Context();
            return CollectionContent(tlc);
        }
        
        /// <summary>
        /// The root IIIF collection, IIIF 2.
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections")]
        public IActionResult TopLevelCollectionV2()
        {
            logger.LogDebug("Request for V2 top level collection");
            var tlc = new IIIF.Presentation.V2.Collection
            {
                Id = uriPatterns.CollectionForAggregation().AsV2(),
                Label = new MetaDataValue("Wellcome Collection"),
                Collections = new List<IIIF.Presentation.V2.Collection>
                {
                    MakeAggregationCollectionV2("subjects", "Works by subject"),
                    MakeAggregationCollectionV2("genres", "Works by genre"),
                    MakeAggregationCollectionV2("contributors", "Works by contributor"),
                    MakeAggregationCollectionV2("digitalcollections", "Works by digital collection"),
                    MakeAggregationCollectionV2("archives", "Archive collections")
                }
            };
            tlc.EnsurePresentation2Context();
            return CollectionContent(tlc);
        }


        /// <summary>
        /// IIIF v3 top level collection for archives, replaces the "lightweight" v2 version
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/archives")]
        [HttpGet("v3/collections/archives")]
        public IActionResult ArchivesTopLevelCollection()
        {
            logger.LogDebug("Request for V3 top level ARCHIVES collection");
            var archiveRoot = CollectionForAggregationId("archives");
            var coll = new Collection
            {
                Id = archiveRoot,
                Label = new LanguageMap("en", "Archives at Wellcome Collection"),
                Items = new List<ICollectionItem>()
            };
            archiveRoot += "/";
            ArchiveCollectionTop noCollection = null;
            foreach (var topLevelArchiveCollection in ddsContext
                .GetTopLevelArchiveCollections()
                .OrderBy(tla => tla.Title))
            {
                if (topLevelArchiveCollection.ReferenceNumber == Manifestation.EmptyTopLevelArchiveReference)
                {
                    noCollection = topLevelArchiveCollection;
                }
                else
                {
                    coll.Items.Add(new Collection
                    {
                        Id = archiveRoot + topLevelArchiveCollection.ReferenceNumber,
                        Label = new LanguageMap("en", topLevelArchiveCollection.Title)
                    });
                }
            }

            if (noCollection != null)
            {
                coll.Items.Add(new Collection
                {
                    Id = archiveRoot + noCollection.ReferenceNumber,
                    Label = new LanguageMap("en", noCollection.Title)
                });
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }

        /// <summary> 
        /// IIIF v2 top level collection for archives, replaces the "lightweight" v2 version
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/archives")]
        public IActionResult ArchivesTopLevelCollectionV2()
        {
            logger.LogDebug("Request for V2 top level ARCHIVES collection");
            var archiveRoot = CollectionForAggregationId("archives").AsV2();
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = archiveRoot,
                Label = new MetaDataValue("Archives at Wellcome Collection"),
                Members = new List<IIIFPresentationBase>()
            };
            archiveRoot += "/";
            ArchiveCollectionTop noCollection = null;
            foreach (var topLevelArchiveCollection in ddsContext
                .GetTopLevelArchiveCollections()
                .OrderBy(tla => tla.Title))
            {
                if (topLevelArchiveCollection.ReferenceNumber == Manifestation.EmptyTopLevelArchiveReference)
                {
                    noCollection = topLevelArchiveCollection;
                }
                else
                {
                    coll.Members.Add(new IIIF.Presentation.V2.Collection
                    {
                        Id = archiveRoot + topLevelArchiveCollection.ReferenceNumber,
                        Label = new MetaDataValue(topLevelArchiveCollection.Title)
                    });
                }
            }

            if (noCollection != null)
            {
                coll.Members.Add(new IIIF.Presentation.V2.Collection
                {
                    Id = archiveRoot + noCollection.ReferenceNumber,
                    Label = new MetaDataValue(noCollection.Title)
                });
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }
        
        /// <summary>
        /// IIIF 3 - Handles all archive CALM ref numbers.
        /// If this is actually a manifest it will redirect to the canonical DDS URL
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/archives/{*referenceNumber}")]
        [HttpGet("v3/collections/archives/{*referenceNumber}")]
        public async Task<IActionResult> ArchivesReference(string referenceNumber)
        {
            logger.LogDebug("Handling potential V3 Archives reference {referenceNumber} on {requestPath}", 
                referenceNumber.LogSafe(), Request.Path.ToString().LogSafe());
            Collection collection;
            if (referenceNumber == Manifestation.EmptyTopLevelArchiveReference)
            {
                logger.LogDebug("{referenceNumber} is top level collection", referenceNumber.LogSafe());
                collection = GetNoCollectionArchive();
            }
            else
            {
                var work = await catalogue.GetWorkByOtherIdentifier(referenceNumber);
                if (work == null)
                {
                    return NotFound();
                }
                if (work.HasIIIFDigitalLocation())
                {
                    // A different path from this one, so there is no loop even if it is the reference asked for
                    var target = ManifestTarget(work, referenceNumber);
                    if (target == null)
                    {
                        logger.LogInformation("Has digital location but can't get a Manifest identifier for {referenceNumber}, return 404", referenceNumber.LogSafe());
                        return NotFound();
                    }
                    return Redirect(uriPatterns.Manifest(target.Value));
                }

                logger.LogDebug("Build an archival node (hierarchical container) for {workId}", work.Id);
                collection = iiifBuilder.BuildArchiveNode(work);
                
            }

            if (collection == null)
            {
                logger.LogDebug("Could not build archival node so return 404");
                return NotFound();
            }
            
            collection.EnsurePresentation3Context();
            return CollectionContent(collection);
        }
        
        
        /// <summary>
        /// The identity of the Manifest or Collection that a work with a IIIF digital location points to
        /// (see <see cref="ManifestIdentifier"/>), or null if there is none or it is not a valid identifier.
        /// </summary>
        private DdsIdentity ManifestTarget(Work work, string requested)
        {
            var identifier = ManifestIdentifier(work, requested);
            if (!identifier.HasText())
            {
                return null;
            }
            try
            {
                return identityService.GetIdentity(identifier);
            }
            catch (FormatException)
            {
                logger.LogWarning("The IIIF location of work {workId} names {identifier}, which is not a valid identifier", work.Id.LogSafe(), identifier.LogSafe());
                return null;
            }
        }

        /// <summary>
        /// The identifier of the Manifest or Collection that a work with a IIIF digital location points to.
        ///
        /// For a digitised item that is a b-number. A work merged from a print and an e-record carries both
        /// b-numbers, and the catalogue may list the print one first, so prefer the b-number in the digital
        /// location itself.
        ///
        /// A born digital item's work carries a b-number too, from its Sierra record, but there is no
        /// Manifest under it: the Manifest is under the archive reference, which is what its digital
        /// location names, in the casing it has in storage. So when the location names no b-number, take
        /// what it does name. If a work has more than one location, prefer the one naming what was asked for.
        ///
        /// The first Sierra b-number remains the last resort, for a location that names nothing we can read.
        /// </summary>
        private static string ManifestIdentifier(Work work, string requested) =>
            work.GetDigitisedBNumbers().FirstOrDefault()
            ?? PresentationIdentifierFor(work, requested)
            ?? work.GetSierraSystemBNumbers().FirstOrDefault();

        private static string PresentationIdentifierFor(Work work, string requested)
        {
            var identifiers = work.GetIiifPresentationIdentifiers().ToList();
            return identifiers.FirstOrDefault(id => SameIdentifier(id, requested))
                   ?? identifiers.FirstOrDefault(id => SameReference(id, requested))
                   ?? identifiers.FirstOrDefault();
        }

        /// <summary>
        /// Whether two identifiers are the same once case is ignored and underscores are read as slashes,
        /// as the identity service reads them: ppjle/a/5/3 and PPJLE_A_5_3 are both PPJLE/A/5/3.
        /// </summary>
        private static bool SameIdentifier(string a, string b) =>
            string.Equals(a.Replace('_', '/'), b.Replace('_', '/'), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A looser match, for the catalogue's form of a reference, which has a slash the identifier does
        /// not: PP/JLE/A/5/3 is PPJLE/A/5/3. Ignores every separator, so PPDBL/B/1/4 and PPDBL/B/14 match
        /// each other here; that is why <see cref="SameIdentifier"/> is tried first.
        /// Only used to choose among one work's own locations.
        /// </summary>
        private static bool SameReference(string a, string b) =>
            string.Equals(ReferenceKey(a), ReferenceKey(b), StringComparison.OrdinalIgnoreCase);

        private static string ReferenceKey(string reference) =>
            new(reference.Where(char.IsLetterOrDigit).ToArray());

        /// <summary> 
        /// IIIF 2 - Handles all archive CALM ref numbers.
        /// If this is actually a manifest it will redirect to the canonical DDS URL
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/archives/{*referenceNumber}")]
        public async Task<IActionResult> ArchivesReferenceV2(string referenceNumber)
        {
            logger.LogDebug("Handling potential V2 Archives reference {referenceNumber} on {requestPath}", 
                referenceNumber.LogSafe(), Request.Path.ToString().LogSafe());
            IIIF.Presentation.V2.Collection collection;
            if (referenceNumber == Manifestation.EmptyTopLevelArchiveReference)
            {
                collection = GetNoCollectionArchiveV2();
            }
            else
            {
                var work = await catalogue.GetWorkByOtherIdentifier(referenceNumber);
                if (work == null)
                {
                    return NotFound();
                }
                if (work.HasIIIFDigitalLocation())
                {
                    var target = ManifestTarget(work, referenceNumber);
                    return target == null ? NotFound() : Redirect(uriPatterns.Manifest(target.Value).AsV2());
                }

                var v3Coll = iiifBuilder.BuildArchiveNode(work);
                if (v3Coll == null)
                {
                    return NotFound();
                }
                collection = ConverterHelpers.GetIIIFPresentationBase<IIIF.Presentation.V2.Collection>(v3Coll);
                collection.Id = v3Coll.Id.AsV2();
                if (v3Coll.Items.HasItems())
                {
                    collection.Members = v3Coll.Items.Select(ConvertArchiveCollectionMemberToV2).ToList();
                }
            }
            collection.EnsurePresentation2Context();
            return CollectionContent(collection);
        }

        private IIIFPresentationBase ConvertArchiveCollectionMemberToV2(ICollectionItem item)
        {
            switch (item)
            {
                case Collection collection:
                    return new IIIF.Presentation.V2.Collection
                    {
                        Id = collection.Id.AsV2(),
                        Label = new MetaDataValue(collection.Label.ToString())
                    };
                case Manifest manifest:
                    return new IIIF.Presentation.V2.Manifest
                    {
                        Id = manifest.Id.AsV2(),
                        Label = new MetaDataValue(manifest.Label.ToString())
                    };
            }

            return null;
        }

        private Collection GetNoCollectionArchive()
        {
            logger.LogDebug("GetNoCollectionArchive V3");
            var collection = new Collection
            {
                Id = uriPatterns.CollectionForAggregation("archives", Manifestation.EmptyTopLevelArchiveReference),
                Label = new LanguageMap("en", Manifestation.EmptyTopLevelArchiveTitle),
                Items = new List<ICollectionItem>()
            };
            foreach (var manifestation in ddsContext.Manifestations.Where(m => m.CollectionTitle == "(no-title)"))
            {
                var labels = new[] {manifestation.PackageLabel, manifestation.ReferenceNumber};
                collection.Items.Add(new Manifest
                {
                    
                    Id = uriPatterns.Manifest(manifestation.PackageIdentifier),
                    Label = new LanguageMap("en", labels),
                    Thumbnail = manifestation.GetThumbnail()
                });
            }

            return collection;
        }
        
        
        private IIIF.Presentation.V2.Collection GetNoCollectionArchiveV2()
        {
            logger.LogDebug("GetNoCollectionArchive V2");
            var collection = new IIIF.Presentation.V2.Collection
            {
                Id = uriPatterns.CollectionForAggregation("archives", Manifestation.EmptyTopLevelArchiveReference).AsV2(),
                Label = new MetaDataValue(Manifestation.EmptyTopLevelArchiveTitle),
                Members = new List<IIIFPresentationBase>()
            };
            foreach (var manifestation in ddsContext.Manifestations.Where(m => m.CollectionTitle == "(no-title)"))
            {
                collection.Members.Add(new IIIF.Presentation.V2.Manifest
                {
                    Id = uriPatterns.Manifest(manifestation.PackageIdentifier).AsV2(),
                    Label = new MetaDataValue(manifestation.ReferenceNumber + " - " + manifestation.PackageLabel)
                });
            }

            return collection;
        }

        ObjectResult DynamicCollectionProblem()
        {
            return Problem("Dynamic collections are disabled because of too many requests", 
                null, 503, "Temporarily unavailable", null);
        }
        
        /// <summary>
        /// An aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}")]
        [HttpGet("v3/collections/{aggregator}")]
        public IActionResult Aggregation(string aggregator)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V3 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", $"Works by {apiType}, by initial"),
                Items = new List<ICollectionItem>()
            };
            var chunkInitials = ddsContext.GetChunkInitials(apiType);
            foreach (char initial in chunkInitials)
            {
                coll.Items.Add(new Collection
                {
                    Id = CollectionForAggregationId(aggregator, null, initial),
                    Label = new LanguageMap("en", $"{apiType}s starting with {initial}")
                });
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }
        
        
        /// <summary>
        /// A partitioned aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/chunked/{aggregator}/{chunk}")]
        [HttpGet("v3/collections/chunked/{aggregator}/{chunk}")]        
        public IActionResult ChunkedAggregation(string aggregator, char chunk)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building CHUNKED V3 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", "Works by " + apiType),
                Items = new List<ICollectionItem>()
            };
            var aggregation = ddsContext.GetChunkedAggregation(apiType, chunk);
            foreach (var aggregationMetadata in aggregation)
            {
                if (aggregationMetadata.Identifier != "Electronic_books.")
                {
                    coll.Items.Add(new Collection
                    {
                        Id = CollectionForAggregationId(aggregator, aggregationMetadata.Identifier),
                        Label = new LanguageMap("none", aggregationMetadata.Label)
                    });
                }
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }
        
        
        
        
        /// <summary>
        /// An aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/{aggregator}")]
        public IActionResult AggregationV2(string aggregator)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V2 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue($"Works by {apiType}, by initial"),
                Members = new List<IIIFPresentationBase>()
            };
            
            var chunkInitials = ddsContext.GetChunkInitials(apiType);
            foreach (char initial in chunkInitials)
            {
                coll.Members.Add(new IIIF.Presentation.V2.Collection
                {
                    Id = CollectionForAggregationId(aggregator, null, initial).AsV2(),
                    Label = new MetaDataValue($"{apiType}s starting with {initial}")
                });
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }
        
        /// <summary>
        /// A partitioned aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/chunked/{aggregator}/{chunk}")]        
        public IActionResult ChunkedAggregationV2(string aggregator, char chunk)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building CHUNKED V2 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue("Works by " + apiType),
                Members = new List<IIIFPresentationBase>()
            };
            var aggregation = ddsContext.GetChunkedAggregation(apiType, chunk);
            foreach (var aggregationMetadata in aggregation)
            {
                if (aggregationMetadata.Identifier != "Electronic_books.")
                {
                    coll.Members.Add(new IIIF.Presentation.V2.Collection
                    {
                        Id = CollectionForAggregationId(aggregator, aggregationMetadata.Identifier).AsV2(),
                        Label = new MetaDataValue(aggregationMetadata.Label)
                    });
                }
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }

        

        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}/{value}")]
        [HttpGet("v3/collections/{aggregator}/{value}")]
        public IActionResult ManifestsByAggregationValue(string aggregator, string value)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V3 ManifestsByAggregationValue for {aggregator}/{value}", aggregator, value);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            int total = ddsContext.GetAggregationCount(apiType, value);
            if (total > ddsOptions.IIIFCollectionAggregationMaxManifests)
            {
                return MakeManifestsByAggregationValueCollection(total, aggregator, value);
            }
            const int maxThumbnails = 50; // to avoid huge collections
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator, value),
                Items = new List<ICollectionItem>()
            };
            int thumbnailCount = 0;
            foreach (var result in ddsContext.GetAggregation(apiType, value))
            {
                var manifest = new Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier),
                    Label = new LanguageMap("none", result.Manifestation.PackageLabel)
                };
                coll.Items.Add(manifest);
                coll.Label ??= new LanguageMap("none", $"{result.CollectionLabel}: {result.CollectionStringValue}");
                if (thumbnailCount++ < maxThumbnails)
                {
                    manifest.Thumbnail = result.Manifestation.GetThumbnail();
                }
            }
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }

        private IActionResult MakeManifestsByAggregationValueCollection(int total, string aggregator, string value)
        {
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator, value),
                Items = new List<ICollectionItem>()
            };
            int pages = total / ddsOptions.IIIFCollectionAggregationMaxManifests;
            if (total % ddsOptions.IIIFCollectionAggregationMaxManifests > 0)
            {
                pages += 1;
            }
            int page = 1;
            while (page <= pages)
            {
                var start = (page - 1) * ddsOptions.IIIFCollectionAggregationMaxManifests + 1;
                var end = start + 99;  // Deliberately do not make this the exact number - this makes it more persistent
                var pageColl = new Collection
                {
                    Id = $"{coll.Id}/paged/{start}-{end}",
                    Label = new LanguageMap("en", $"Page {page} of {aggregator}/{value}")
                };
                coll.Items.Add(pageColl);
                page++;
            }
            
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }


        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}/{value}/paged/{range}")]
        [HttpGet("v3/collections/{aggregator}/{value}/paged/{range}")]
        public IActionResult ManifestsByAggregationValuePage(string aggregator, string value, string range)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            int skip = 0;
            int take = ddsOptions.IIIFCollectionAggregationMaxManifests;

            if (range.HasText() && range.IndexOf("-", StringComparison.Ordinal) != -1)
            {
                int rangeStart;
                if (int.TryParse(range.SplitByDelimiterIntoArray('-')[0], out rangeStart))
                {
                    skip = rangeStart - 1;
                }
            }
            
            var coll = new Collection
            {
                Id = $"{CollectionForAggregationId(aggregator, value)}/paged/{range}",
                Items = new List<ICollectionItem>()
            };
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            foreach (var result in ddsContext.GetAggregation(apiType, value, skip, take))
            {
                var manifest = new Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier),
                    Label = new LanguageMap("none", result.Manifestation.PackageLabel)
                };
                coll.Items.Add(manifest);
                coll.Label ??= new LanguageMap("none", $"{range} - {result.CollectionLabel}: {result.CollectionStringValue}");
            }
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }


        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/{aggregator}/{value}")]
        public IActionResult ManifestsByAggregationValueV2(string aggregator, string value)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            // NB - we haven't added the extra intermediate page for collections over 100 manifests to the V2
            // It's only in the V3. if we see people crawling the V2 and causing memory issues, that behaviour can
            // be reproduced here.
            logger.LogDebug("Building V2 ManifestsByAggregationValue for {aggregator}/{value}", aggregator, value);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator, value).AsV2(),
                Members = new List<IIIFPresentationBase>()
            };
            foreach (var result in ddsContext.GetAggregation(apiType, value))
            {
                var manifest = new IIIF.Presentation.V2.Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier).AsV2(),
                    Label = new MetaDataValue(result.Manifestation.PackageLabel)
                };
                coll.Members.Add(manifest);
                coll.Label ??= new MetaDataValue($"{result.CollectionLabel}: {result.CollectionStringValue}");
            }
            coll.EnsurePresentation2Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }
        
        
        private Collection MakeAggregationCollection(string aggregator, string label)
        {
            return new()
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", label)
            };
        }
        
        
        private IIIF.Presentation.V2.Collection MakeAggregationCollectionV2(string aggregator, string label)
        {
            return new()
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue(label)
            };
        }

        /// <summary>
        /// Allow ID domain to be rewritten for local dev convenience
        /// </summary>
        /// <param name="aggregator"></param>
        /// <param name="value"></param>
        /// <param name="chunk"></param>
        /// <returns></returns>
        private string CollectionForAggregationId(string aggregator, string value = null, char chunk = Char.MinValue)
        {
            string id;
            if (chunk != char.MinValue)
            {
                id = uriPatterns.CollectionForAggregation(aggregator, chunk);
            }
            else if (value != null)
            {
                id = uriPatterns.CollectionForAggregation(aggregator, value);
            }
            else
            {
                id = uriPatterns.CollectionForAggregation(aggregator);
            }

            if (string.IsNullOrWhiteSpace(ddsOptions.RewriteDomainLinksTo))
            {
                return id;
            }
            return id.Replace(ddsOptions.LinkedDataDomain!, ddsOptions.RewriteDomainLinksTo);

        }
        
        private string RequiredRedirect(DdsIdentity ddsId, string requestedForm, Func<string, string> transformer)
        {
            if (ddsId.PackageIdentifier.IsBNumber())
            {
                // Don't call NormaliseBNumber without some lightweight new-DDS-specific checks first
                if (requestedForm.Contains('_'))
                {
                    // Likely a manifestation identifier, proceed
                    return null;
                }
                if (requestedForm.StartsWith('b') && requestedForm.Length == 9)
                {
                    // looks like a normal b-number
                    char checkDigit = requestedForm[8];
                    if (Char.IsDigit(checkDigit) || 'x' == checkDigit)
                    {
                        // still looks like a normal b number. In the new DDS, where we don't expect 
                        // Sierra links directly, we WON'T normalise these. An incorrect check digit is a 404,
                        // rather than something we correct. However, if the check digit is `a` we will correct it.
                        return null;
                    }
                }
                var normalised = WellcomeLibraryIdentifiers.GetNormalisedBNumber(requestedForm, false);
                if (normalised != requestedForm)
                {
                    return transformer(normalised);
                }
            }

            if (ddsId.ToString() != requestedForm)
            {
                // We want the normalised form of the identifier
                return transformer(ddsId.ToString());
            }
            
            return null;
        }
    }
    
    

    static class PresentationControllerX
    {
        public static string AsV2(this string id) => WithVersion(id, "v2/");

        public static string AsV3(this string id) => WithVersion(id, "v3/");

        // Only the first /presentation/ is the path's own: an identifier can contain the word too
        // (/presentation/x/presentation/y must become /presentation/v3/x/presentation/y)
        private static string WithVersion(string id, string version)
        {
            const string presentation = "/presentation/";
            var at = id.IndexOf(presentation, StringComparison.Ordinal);
            return at < 0 ? id : id.Insert(at + presentation.Length, version);
        }
    }
}