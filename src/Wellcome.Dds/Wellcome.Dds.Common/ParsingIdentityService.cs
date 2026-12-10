using System;
using System.Collections.Generic;
using Microsoft.Extensions.Caching.Memory;
using Utils;

namespace Wellcome.Dds.Common;

public class ParsingIdentityService(
    IMemoryCache memoryCache)
    : IIdentityService
{
    private const char Underscore = '_';
    private const char Slash = '/';
    private static readonly char[] Separators = [Underscore, Slash];

    public DdsIdentity GetIdentity(string s)
    {
        return GetIdentity(s, null);
    }

    /// <summary>
    /// Whether <see cref="Parse"/> gave this identity one casing however it was asked for. True for a
    /// b number and anything under one. False for an archive reference, which keeps the casing of
    /// the request because only a stored record knows the true one.
    ///
    /// This is about the form of the identifier and not where the item came from: born-digital
    /// material keyed on a b number would still be normalised.
    /// </summary>
    public static bool NormalisesCase(DdsIdentity identity)
    {
        return identity.PackageIdentifier.IsBNumber();
    }
    
    public DdsIdentity GetIdentity(string s, string? generators)
    {
        if (s.IsNullOrWhiteSpace())
        {
            throw new FormatException("Identifier has no content");
        }
        var lowered = s.ToLowerInvariant();
        // This lowered form is not the fully normalised form; we might cache under different keys
        if (memoryCache.TryGetValue(lowered, out DdsIdentity cachedIdentity))
        {
            return cachedIdentity;
        }

        var ddsIdentity = Parse(s);
        var possibleCacheKeys= GetCacheKeys(ddsIdentity, lowered);
        foreach(var key in possibleCacheKeys)
        {
            memoryCache.Set(key, ddsIdentity);
        }
        return ddsIdentity;
    }

    public DdsIdentity RegisterAuthoritativeChild(string s)
    {
        // Nothing to persist in a parse-only implementation.
        return GetIdentity(s);
    }

    public static DdsIdentity Parse(string rawString)
    {
        var parts = rawString.Split(Separators);
        var hasBNumber = false;
        string source, value, pathElementSafe, packageIdentifier, packageIdentifierPathElementSafe;
        if (parts.Length > 0 && parts[0].IsBNumber())
        {
            // Explicitly throw if we see a bNumber/sequenceIndex format
            if (parts.Length == 2 && rawString[parts[0].Length] == '/')
            {
                throw new FormatException("BNumber / SequenceIndex format no longer supported.");
            }
            source = Source.Sierra; // For now
            hasBNumber = true;
            // A missing check digit or the 'a' placeholder self-corrects to the canonical b number,
            // but a WRONG check digit is not a valid identifier: throw FormatException so callers
            // treat it as not-found (the documented behaviour) rather than serving the corrected
            // manifest at a misspelled URL.
            try
            {
                packageIdentifier = WellcomeLibraryIdentifiers.GetNormalisedBNumber(parts[0], true)
                    ?? throw new FormatException($"'{parts[0]}' looks like a b number but could not be normalised");
            }
            catch (ArgumentException ex)
            {
                throw new FormatException(ex.Message);
            }
            value = rawString.ReplaceFirst(parts[0], packageIdentifier).ToLowerInvariant();
            packageIdentifierPathElementSafe = packageIdentifier;
            pathElementSafe = value; // e.g., b19974760_020_024
        }
        else
        {                
            // The supplied value was not a b number, or something that started with a b number.
            // Is there anything that would let us distinguish between a CALM ID and some other string?
            // For now, we can assume that the identifier might be born-digital, but we can no longer
            // dismiss is as invalid at this stage. We are assuming that anything that doesn't start with a 
            // BNumber is a potential born digital identifier.
            source = Source.Calm; // For now
            value = rawString.Replace(Underscore, Slash); // we can't normalise case for CALM identifiers
            packageIdentifier = value;
            packageIdentifierPathElementSafe = packageIdentifier.Replace(Slash, Underscore);
            pathElementSafe = packageIdentifierPathElementSafe;
        }
        var identity = new DdsIdentity
        {
            Value = value,
            LowerCaseValue = value.ToLowerInvariant(),
            PackageIdentifier = packageIdentifier,
            PackageIdentifierPathElementSafe = packageIdentifierPathElementSafe,
            PathElementSafe = pathElementSafe,
            Source = source,
            IsPackageLevelIdentifier = true,
            Level = IdentifierLevel.Package,
            FromGenerator = false,
            StorageSpaceValidated = false,
            SourceValidated = false,
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow
        };
        if (hasBNumber)
        {
            // These will no longer be true if some b numbers come through archivematica
            // ??? What about something parsed from a CALM ID that has a b number?
            // This class represents a particular identity and also gives alternatives
            // The result will be different if the starting string is different
            identity.StorageSpace = StorageSpace.Digitised;
            identity.Generator = Generator.Goobi; 
            
            if (parts.Length > 1 && value.StartsWith(packageIdentifier + Underscore))
            {
                identity.VolumePart = packageIdentifier + Underscore + parts[1];
                identity.IsPackageLevelIdentifier = false;
                identity.Level = IdentifierLevel.Volume;
            }
            if (parts.Length > 2)
            {
                // Only true for Chemist and Druggist, so far
                identity.IssuePart = packageIdentifier + Underscore + parts[1] + Underscore + parts[2];
                identity.Level = IdentifierLevel.Issue;
            }
        }
        else
        {
            identity.StorageSpace = StorageSpace.BornDigital;
            identity.Generator = Generator.Archivematica; 
        }
            
        if (identity.PackageIdentifier.HasText() && identity.PackageIdentifierPathElementSafe.HasText() && identity.StorageSpace.HasText())
        {
            return identity;
        }

        throw new FormatException("Could not parse identifier");
    }

    private List<string> GetCacheKeys(DdsIdentity ddsIdentity, string originalString)
    {
        // In a lookup implementation, this could include the catalogue API 
        // It returns the various normalised forms.
        var keys = new List<string> { ddsIdentity.Value.ToLowerInvariant() };
        var pathLower = ddsIdentity.PathElementSafe.ToLowerInvariant();
        if (pathLower != keys[0])
        {
            keys.Add(pathLower);
        }

        if (!keys.Contains(originalString))
        {
            keys.Add(originalString);
        }
        return keys;
    }

}