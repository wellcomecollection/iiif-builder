using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Utils;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;

namespace Wellcome.Dds.Repositories.Identifiers
{
    /// <summary>
    /// See <see cref="IIdentityCrossCheck"/>. Deliberately does not use <see cref="IIdentifierNavigator"/>:
    /// the navigator depends on IIdentityService, and this is called from inside one.
    ///
    /// Every result is logged in one line beginning "Identity cross-check", so that the lines can be
    /// found and counted by outcome.
    /// </summary>
    public class IdentityCrossCheck : IIdentityCrossCheck
    {
        // Identifier types that say a work is mastered where each Source says it is. The Folio and
        // Axiell types are here so that a migrated work is not reported as a disagreement.
        private static readonly string[] LibrarySystemTypes =
        {
            SourceSystems.SierraSystemNumber, SourceSystems.FolioInstance, SourceSystems.FolioInstanceHrid
        };
        private static readonly string[] ArchiveSystemTypes =
        {
            SourceSystems.CalmRecordId, SourceSystems.AxiellGuid
        };

        private readonly IIdentifiersApi identifiersApi;
        private readonly ICatalogue catalogue;
        private readonly ILogger<IdentityCrossCheck> logger;

        public IdentityCrossCheck(
            IIdentifiersApi identifiersApi,
            ICatalogue catalogue,
            ILogger<IdentityCrossCheck> logger)
        {
            this.identifiersApi = identifiersApi;
            this.catalogue = catalogue;
            this.logger = logger;
        }

        public IdentityCrossCheckResult Check(DdsIdentity identity, string? searchWorkId)
        {
            var result = new IdentityCrossCheckResult(identity.PackageIdentifier) { SearchWorkId = searchWorkId };
            try
            {
                Compare(identity, result);
            }
            catch (Exception ex)
            {
                // A comparison must never get in the way of processing the workflow message.
                result.Outcome = IdentityCrossCheckOutcome.Error;
                result.Error = ex.Message;
            }
            Log(identity, result);
            return result;
        }

        private void Compare(DdsIdentity identity, IdentityCrossCheckResult result)
        {
            if (!identifiersApi.IsEnabled)
            {
                result.Outcome = IdentityCrossCheckOutcome.Skipped;
                return;
            }

            // The registry mints the METS work under "mets" with the package identifier as its value,
            // lower-cased for archive references; the lookup is not case-sensitive.
            // Synchronous because the identity service is (as its own catalogue call is).
            var set = identifiersApi.GetSiblingsBySourceIdentifier(SourceSystems.Mets, identity.PackageIdentifier).Result;
            result.RegistryCanonicalId = set?.CanonicalId;

            Work? registryWork = null;
            if (result.RegistryCanonicalId != null)
            {
                try
                {
                    // The METS work is not public; the catalogue API redirects its id to the work it was merged into.
                    registryWork = catalogue.GetWorkByWorkId(result.RegistryCanonicalId).Result;
                }
                catch (AggregateException ex) when (ex.InnerException is HttpRequestException
                                                    {
                                                        StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone
                                                    })
                {
                    registryWork = null;
                }
            }

            if (registryWork?.Id != null)
            {
                result.RegistryWorkId = registryWork.Id;
                result.RegistryWorkIdentifierTypes = registryWork.Identifiers.AnyItems()
                    .Select(i => i.IdentifierType?.Id)
                    .Where(type => type.HasText())
                    .Select(type => type!)
                    .Distinct()
                    .ToList();
                result.SourceBorneOut = SourceIsBorneOut(identity.Source, result);
            }

            var bySearch = result.SearchWorkId.HasText();
            var byRegistry = result.RegistryWorkId.HasText();
            if (bySearch && byRegistry)
            {
                result.Outcome = result.SearchWorkId == result.RegistryWorkId
                    ? IdentityCrossCheckOutcome.Agree
                    : IdentityCrossCheckOutcome.Disagree;
            }
            else if (byRegistry)
            {
                result.Outcome = IdentityCrossCheckOutcome.RegistryOnly;
            }
            else if (bySearch)
            {
                result.Outcome = result.RegistryCanonicalId == null
                    ? IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow
                    : IdentityCrossCheckOutcome.SearchOnlyNoWorkAtCanonicalId;
            }
            else
            {
                result.Outcome = IdentityCrossCheckOutcome.Neither;
            }
        }

        private static bool? SourceIsBorneOut(string? source, IdentityCrossCheckResult result)
        {
            switch (source)
            {
                case Source.Sierra:
                    return result.RegistryWorkIdentifierTypes.Intersect(LibrarySystemTypes).Any();
                case Source.Calm:
                    return result.RegistryWorkIdentifierTypes.Intersect(ArchiveSystemTypes).Any();
                default:
                    return null;
            }
        }

        private void Log(DdsIdentity identity, IdentityCrossCheckResult result)
        {
            if (result.Outcome == IdentityCrossCheckOutcome.Skipped)
            {
                logger.LogDebug("Identity cross-check {Outcome} for {PackageIdentifier}: the Identifiers API is not enabled",
                    result.Outcome, result.PackageIdentifier.LogSafe());
                return;
            }

            // Agreement with the source borne out is the expected case; anything else is worth a look.
            var unremarkable = result.Outcome == IdentityCrossCheckOutcome.Agree && result.SourceBorneOut != false;
            logger.Log(unremarkable ? LogLevel.Information : LogLevel.Warning,
                "Identity cross-check {Outcome} for {PackageIdentifier}: search gave {SearchWorkId}, registry gave {RegistryWorkId} (via mets canonical id {RegistryCanonicalId}); stored source {Source} borne out: {SourceBorneOut}; work identifier types: {IdentifierTypes}; error: {Error}",
                result.Outcome,
                result.PackageIdentifier.LogSafe(),
                result.SearchWorkId ?? "(none)",
                result.RegistryWorkId ?? "(none)",
                result.RegistryCanonicalId ?? "(none)",
                identity.Source,
                result.SourceBorneOut?.ToString() ?? "(not judged)",
                string.Join(", ", result.RegistryWorkIdentifierTypes),
                result.Error ?? "(none)");
        }
    }
}
