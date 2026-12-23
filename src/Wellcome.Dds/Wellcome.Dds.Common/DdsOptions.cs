namespace Wellcome.Dds.Common
{
    // Which class Library does this class live in?
    public class DdsOptions
    {
        /// <summary>
        /// The scheme and host that will be emitted when generating IIIF JSON
        /// E.g., https://iiif.wellcomecollection.org
        /// TODO - leave this with the name "LinkedDataDomain" for now, for ease of migration,
        /// but later, refactor to "SchemeAndHost"
        /// </summary>
        public string? LinkedDataDomain { get; set; }
        
        /// <summary>
        /// Used by Wellcome.Dds.Server or dashboard, just before the point of delivery, to replace
        /// the LinkedDataDomain value with an alternative - e.g., http://localhost:8084
        ///
        /// This allows loading previously created IIIF resources from stage or live buckets rather than
        /// having to create new IIIF if you need to point links to different locations.
        ///
        /// It also allows for A/B testing.
        /// This will not alter the path part of any URLs.
        /// </summary>
        public string? RewriteDomainLinksTo { get; set; }
        
        /// <summary>
        /// Similar to RewriteDomainLinksTo but for the DLCS. 
        /// This will not alter the path part of any URLs.
        /// </summary>
        public string? RewriteDlcsLinksHostTo { get; set; }
        
        /// <summary>
        /// For the DLCS you might want to point directly at a DLCS instance rather than through
        /// Cloudfront rewritten URLs. If this value is present (and > 0) the path part of the URL
        /// will be transformed, inserting the space value provided where necessary.
        /// </summary>
        public int? RewriteDlcsLinksSpaceTo { get; set; }
        
        public bool AvoidCaching { get; set; }
        public string? EarliestJobDateTime { get; set; }
        public int MinimumJobAgeMinutes { get; set; }
        
        public string? GoobiCall { get; set; }

        // New, Catalogue
        public string? ApiWorkTemplate { get; set; }
        public string? WellcomeCollectionApi { get; set; }

        // New, Dds
        public string? DlcsOriginUsername { get; set; }
        public string? DlcsOriginPassword { get; set; }

        // These FOUR can probably go, as we don't use these old APIs any more
        public string? PinVerifyUrlFormat { get; set; } // suggest this should be secret
        
        public string? DlcsReturnUrl { get; set; }
        
        // TODO: Move the following 5 AWS settings to separate class
        // Buckets
        public string? PresentationContainer { get; set; }
        public string? TextContainer { get; set; }
        public string? AnnotationContainer { get; set; }
        
        // Workflow
        public string[]? WorkflowMessageListenQueues { get; set; }
        public bool WorkflowMessagePoll { get; set; }

        /// <summary>
        /// Workflow messages should carry a package-level identifier (b30454785), but Goobi has sent
        /// manifestation-level ones (b30454785_0001). When true, such a message is taken to mean its
        /// package. When false, it is rejected: recorded as a finished job with an error, under the
        /// identifier as sent, and not processed. Turn off once senders are fixed.
        /// </summary>
        public bool AcceptManifestationLevelWorkflowIdentifiers { get; set; }

        /// <summary>
        /// What the WorkflowProcessor does with the catalogue's identifier registry (RFC 089).
        /// Off: nothing. Shadow: when a workflow job is run, ask the registry which work the
        /// package belongs to, compare with the answer from the catalogue search, and log the
        /// result. Nothing that is built, stored or served changes. Needs the IdentifiersApi
        /// section to carry a key; without one the comparison is skipped. Not turned on anywhere
        /// yet: see docs/identifiers-api-and-dds-identity.md, step 3.
        ///
        /// The value must be "Off" or "Shadow" (in any case), or absent. Each application checks this
        /// when it starts (see <see cref="HasKnownIdentifiersApiMode"/>) and does not start with
        /// anything else, an empty string included. So an environment variable for it must not
        /// default to empty: leave it unset. Only the workflow processor uses the setting.
        /// </summary>
        public IdentifiersApiMode IdentifiersApiMode { get; set; } = IdentifiersApiMode.Off;

        public const string UnknownIdentifiersApiModeMessage =
            "Dds:IdentifiersApiMode must be Off or Shadow, or not set at all";

        /// <summary>
        /// A number binds to an enum whether or not it is one of its values ("2" would be neither Off
        /// nor Shadow), so being bound is not enough.
        /// </summary>
        public static bool HasKnownIdentifiersApiMode(DdsOptions options)
        {
            return System.Enum.IsDefined(options.IdentifiersApiMode);
        }
        public string? DashboardPushBornDigitalQueue { get; set; }
        public string? DashboardPushDigitisedQueue { get; set; }
        
        public bool ReferenceV0SearchService { get; set; }
        public bool UseRequiredStatement { get; set; }
        public bool BuildWholeManifestLineAnnotations { get; set; }
        
        public string? IncludeExtraAccessConditionsInManifest { get; set; }
        
        public int PlaceholderCanvasCacheTimeDays { get; set; }

        /// <summary>
        /// How long (minutes) to cache an authoritative identity - one confirmed by a generator and
        /// backed by a database record. Longer, because it is the source of truth and rarely changes.
        /// </summary>
        public int IdentityCacheMinutes { get; set; } = 60;

        /// <summary>
        /// How long (minutes) to cache a provisional identity - one derived only from parsing, not yet
        /// confirmed by a generator. Shorter, because it may be superseded by an authoritative record
        /// created on another instance.
        /// </summary>
        public int ProvisionalIdentityCacheMinutes { get; set; } = 5;

        public bool ArchivematicaStrictDirectoryOrder { get; set; } = false;

        public int IIIFCollectionAggregationMaxManifests { get; set; } = 100;
        public bool UseDlcsForThumbSizes { get; set; } = true;
        
        /// <summary>
        /// In the two step workflow, how long before we give up waiting for DLCS to finish batches
        /// before we make the IIIF Manifest anyway?
        /// </summary>
        public int MaximumWaitTimeForDlcsBatchesHours { get; set; } = 48;

        /// <summary>
        /// Comma-separated archive collections, by the first part of the reference number ("GALTON,PENROSE").
        /// For works in these collections, if every image file name matches the reference number of one of
        /// the work's parts, the Manifest is given a Range for each part. Empty or absent: turned off.
        /// See docs/archive-substructure.md
        /// </summary>
        public string? ArchiveSubstructureCollections { get; set; }

        // Whether to return IIIF Collections from DB queries
        public bool DynamicCollectionsEnabled { get; set; } = true;
    }
}
