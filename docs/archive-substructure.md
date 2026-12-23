 Look at the METS files in C:\tmp\mets\wellcome\archive-substructure and compare with their works in the Catalogue API, and see that there is sub-structure:
 "C:\tmp\mets\wellcome\archive-substructure\Galton-subs.png"

The METS has no substructure, so we can't use logical structmaps to create ranges. Each has one logical division and a flat run of pages, so the manifests are faithful to it. The grouping exists only in the *image file names*.

┌────────────────┬────────┬────────────┬─────────────────────────────┬────────────────────────────┐
│      File      │ Images │ Name stems │ Matching a catalogue record │ Descendants without images │
├────────────────┼────────┼────────────┼─────────────────────────────┼────────────────────────────┤
│ GALTON/3/2/1   │    532 │        202 │                         202 │ 1 (GALTON/3/2/1/1)         │
├────────────────┼────────┼────────────┼─────────────────────────────┼────────────────────────────┤
│ PENROSE/2/35/4 │    453 │        108 │                         108 │ 0                          │
├────────────────┼────────┼────────────┼─────────────────────────────┼────────────────────────────┤
│ GALTON/1/1/9/5 │    303 │         29 │                          29 │ 33, all below …/5/7        │
└────────────────┴────────┴────────────┴─────────────────────────────┴────────────────────────────┘

Every stem matches a reference number once normalised (lower case, separators as one, leading zeros dropped: galton_01_01_09_05_01 is GALTON/1/1/9/5/1).

Three things:

- A child with no images (GALTON/3/2/1/1): no Range, or an empty one.
- Records described deeper than they were photographed (the 33 under GALTON/1/1/9/5/7): the Range belongs on the ancestor that has images.
- Canvas order is the file names' string order (…/10, …/100, …/101 before …/2), not the catalogue's. Ranges in catalogue order would let a viewer offer the right sequence without moving a canvas.

When building a Manifest, we already fetch the Catalogue API to decorate the Manifest with its descriptive metadata.
But when there is substructure as here (`parts` in the Catalogue API JSON), **AND** we can match the part `referenceNumber` to a file name (after transformation), then we could not only create IIIF Ranges but apply the same `label`, `metadata` etc we already decorate the manifest with.

If each Range carried the child's reference number and work id as well as its title, an item's page could find its canvases without any guessing.

One thing to beware of - whether the sudden appearance of Ranges in these Manifests would break the work page view - https://wellcomecollection.org/works/c4ejyqdb/items - or whether it would just gain useful navigation from them.

## Review notes, 2026-12-23

Checked against the five METS files, the live Catalogue API and Manifests, and the website's source. The table above is confirmed: every stem matches a direct child, no two children normalise to the same reference, and every canvas is covered.

The other two sample files, PP/CRI/E/1/19/7 and PP/CRI/J/1/4/3/2, correctly get no Ranges. Neither work has any `parts`, and all their images are named after the work itself, so there is nothing to divide.

### Building the Ranges

- **Existing METS Ranges.** Decided 2026-12-23: where every canvas matches, replace METS Ranges that are *all* labelled "Letter"; any other METS Ranges are kept. 46 Penrose works have these "Letter" Ranges, covering only some of the canvases and sometimes several letters at once, and 45 of them match fully. Worth asking Wellcome why they were added.
- **Limited by collection.** Decided 2026-12-23: a setting lists the collections this applies to, initially GALTON and PENROSE, on top of the matching rules.
- **All or nothing.** Create Ranges only if every canvas's stem matches a direct child or the work itself, and at least two children have images. Canvases that match the work itself stay out of the Ranges. Anything else leaves the Manifest exactly as it is now, with a log line: partial contents would mislead.
- **Order.** Follow `parts`, which is already in catalogue order. Canvases do not move.
- **Children with no images** get no Range. An empty one gives the viewer nothing to link to.
- **Label.** Title plus reference number, e.g. `Tyndall, John (GALTON/3/2/1/…)`. See the website section below: this is needed, not cosmetic.
- **Range id.** Base it on the file name stem, which is more stable than the title or other catalogue data.
- **Links.** Work id in `homepage`, reference number in `metadata`.

### Loading the children's metadata

The entries in `parts` are stubs: work id, title, reference number and little else. That is enough for the Range, its label and its links. The full records can be loaded with `works?partOf={id}` plus the usual includes, 100 to a page, and then `MetadataBuilder` can be reused. This returns all descendants, so keep only the children that matched. `BuildManifest` will need to be passed the work.

If that request fails, keep the Ranges and leave out the extra metadata, with a warning in the log. The Ranges do not depend on it, so it should not fail the build.

### Works that don't follow the naming convention

This must never stop, slow or break a build. The matching is therefore a single pass over the canvases with a dictionary lookup for each one:

1. If the work has no `parts`, or has METS Ranges that we are keeping, stop.
2. Build a dictionary of normalised reference number to child from the `parts` already in memory, ignoring children with no reference number (766 digitised works have only such children). If none are left, stop. If two children normalise to the same key, stop.
3. For each canvas, split the file name on its separators, drop the last segment (the page number) and look the rest up. At the first one that matches neither a child nor the work, stop.
4. Only after every canvas has matched, load the children's metadata.

"Stop" always means the Manifest is built as it is today. In particular:

- No recursion, no walking up or down the archive tree, no retries, no fuzzy matching, and no regular expressions that can backtrack.
- No extra requests for a work that doesn't match, because steps 1 to 3 use only data already loaded.
- The metadata request has a fixed maximum number of pages and a timeout. Past either, carry on without the metadata.
- A naming mismatch is an ordinary result, not an exception.
- The setting that lists the collections also turns the feature off: an empty list means no work is considered.

What this cannot detect is a coincidence: files that look like a child's reference but mean something else, e.g. `x_1_2_0001` where 2 is a volume rather than child X/1/2. The survey found no clear case of this, but it checked names, not the images themselves.

Tests should include: children with no reference number, a work whose own reference is a range (`RAMC/380/3/1-9`), b number file names, no page number, letters in the reference, mixed matching and non-matching files, two children with the same key, and a failed metadata request.

### Effect on the website

From reading the source (not yet tried in a browser), Ranges should not break the items page. The viewer's sidebar gains a "Contents" section.

However, the site's `groupRanges` merges neighbouring Ranges with the same label. In GALTON/3/2/1, 120 of the 202 titles are duplicates, and with plain titles 46 letters would disappear from the contents. Including the reference number in the label avoids this.

Letting a child's own page find its canvases needs website work too, so treat that as a second phase.

### Survey results, 2026-12-23

From the catalogue dump of 2026-12-22 and the published Manifests. 1,277 archive works have both `parts` and digitised images. In 766 of them no child has a reference number, so they are skipped. The matching rules were run on the Manifests of all the other 511:

| Result | Works | Where |
| --- | --- | --- |
| Every canvas matches a child, no Ranges now | 424 | Galton 230, Penrose 193, WA 1 |
| Already has "Letter" Ranges from METS | 46 | Penrose; 45 of them also match fully |
| Some canvases match | 8 | Galton 7, Penrose 1 |
| All images named after the work itself | 13 | RET 7, RAMC 2, Galton, WA, SA, PP 1 each |
| Nothing matches | 20 | WF 16, SA 3, UGC 1 |

- **So this is a Galton and Penrose feature.** In 4 of the 424, only one child has images, so a Range would cover the whole Manifest; the two-child rule leaves them out. That makes 420 works, or 465 with the Penrose "Letter" works.
- **The other collections fall out cleanly.** Most of the works where nothing matches have plain file names such as `0001.jp2`.
- **Size.** The largest full match has 3,022 canvases.
- **Children digitised separately.** In 7 of the 424, some children are marked as available online themselves. The ones checked, under GALTON/2/11/4 and WA/HMM/PR/3-8, have their own Manifests. Decided 2026-12-23: make the Ranges anyway, and leave linking to the children's own Manifests for later.

Nine works narrowly miss, and would get no Ranges until the data is corrected. The likely causes, for Wellcome to confirm:

| Work | Problem |
| --- | --- |
| GALTON/3/3/18 | Catalogue has a child `GALTON/3/3/18/9/1`; images say `18_01` |
| GALTON/2/8/5/2 | Catalogue has a child `GALTON/2/8/5/7/9`; images say `2_8_5_2_9` |
| PENROSE/2/45/14 | Images named `penrose_2_45_41_5`; child is `2/45/14/5` |
| GALTON/2/9/6/3/5 | Images named `galton_3_9_6_3_5_2`; child is `2/9/6/3/5/2` |
| GALTON/2/7/2/9 | Images for item 25, no such child |
| GALTON/2/4/18/18/1 | Images for item 20, no such child |
| GALTON/2/9/6/10/3 | Images for item 16, no such child |
| GALTON/3/1/2 | Images for item 6, no such child |
| PENROSE/3/6 | Images for item 28, no such child (also has "Letter" Ranges) |

### Status, 2026-12-23

Implemented on `feature/archive-substructure`, following the rules above:

- `ArchiveSubstructure` does the matching, and makes no requests. `IIIFBuilder.AddArchiveSubstructure` uses it, after the METS Ranges have been made.
- `Dds:ArchiveSubstructureCollections` is the setting, a comma-separated list. It is `GALTON,PENROSE` in Staging, Staging-Prod and Production, for the dashboard and the workflow processor. A Manifest only changes when it is next rebuilt.
- The Range id uses the normalised stem, e.g. `/ranges/galton_3_2_1_10`, with no leading zeros.
- Titles in Range labels have their HTML removed.
- The metadata request is limited to 10 pages of 100 and 30 seconds. The largest work needs 3 pages.

The matching code was run on the 511 surveyed works: 465 get Ranges, 4,630 in all, and every canvas in those works is in a Range.

13 works were rebuilt on staging-prod and checked, and three of them were looked at on a local copy of the website.

Still to do: rebuild the 465 works in Production, starting with one or two.
