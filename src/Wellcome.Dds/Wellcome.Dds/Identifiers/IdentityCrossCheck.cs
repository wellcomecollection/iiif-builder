using System.Collections.Generic;
using Wellcome.Dds.Common;

namespace Wellcome.Dds.Identifiers
{
    public enum IdentityCrossCheckOutcome
    {
        /// <summary>The comparison was not made: the Identifiers API is not enabled here.</summary>
        Skipped,
        /// <summary>The registry and the catalogue search reached the same work.</summary>
        Agree,
        /// <summary>They reached different works.</summary>
        Disagree,
        /// <summary>The registry led to a work; the search found none, or could not choose between several.</summary>
        RegistryOnly,
        /// <summary>The search found a work; the registry has no mets row for the package.</summary>
        SearchOnlyNoRegistryRow,
        /// <summary>The search found a work; the registry has a row but the catalogue has no work at its canonical id.</summary>
        SearchOnlyNoWorkAtCanonicalId,
        /// <summary>Neither route found a work.</summary>
        Neither,
        /// <summary>The registry or the catalogue could not be asked.</summary>
        Error
    }

    /// <summary>
    /// The result of asking the registry which work a package belongs to and comparing that with
    /// what the catalogue search said (docs/identifiers-api-and-dds-identity.md, step 3).
    /// </summary>
    public class IdentityCrossCheckResult
    {
        public IdentityCrossCheckResult(string packageIdentifier)
        {
            PackageIdentifier = packageIdentifier;
        }

        public string PackageIdentifier { get; }
        public IdentityCrossCheckOutcome Outcome { get; set; } = IdentityCrossCheckOutcome.Skipped;

        /// <summary>The work id the catalogue search gave on this pass, if any.</summary>
        public string? SearchWorkId { get; set; }

        /// <summary>The registry's canonical id for the package as a mets identifier: the METS work, not the public one.</summary>
        public string? RegistryCanonicalId { get; set; }

        /// <summary>The public work the catalogue redirects that canonical id to.</summary>
        public string? RegistryWorkId { get; set; }

        /// <summary>
        /// The identifier types on the work the registry led to (sierra-system-number, calm-record-id, ...).
        /// </summary>
        public IReadOnlyList<string> RegistryWorkIdentifierTypes { get; set; } = new List<string>();

        /// <summary>
        /// Whether those types bear out the stored Source. Null when there is no work to judge by.
        /// </summary>
        public bool? SourceBorneOut { get; set; }

        public string? Error { get; set; }
    }

    public interface IIdentityCrossCheck
    {
        /// <summary>
        /// Compare and log. Never throws, and changes nothing: the identity passed in is only read.
        /// </summary>
        /// <param name="identity">A package-level identity that has just taken the write path</param>
        /// <param name="searchWorkId">The work id the catalogue search gave on this pass, or null</param>
        IdentityCrossCheckResult Check(DdsIdentity identity, string? searchWorkId);
    }
}
