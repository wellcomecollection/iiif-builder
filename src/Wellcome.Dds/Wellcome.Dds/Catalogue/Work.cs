namespace Wellcome.Dds.Catalogue
{
    public class Work : CatalogueEntity
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string[]? AlternativeTitles { get; set; }
        public string? ReferenceNumber { get; set; }
        public string? Description { get; set; }
        public string? PhysicalDescription { get; set; }
        public LabelledEntity? WorkType { get; set; }
        public string? Lettering { get; set; }
        public Contributor[]? Contributors { get; set; }
        public Identifier[]? Identifiers { get; set; }
        public Classification[]? Subjects { get; set; }
        public Classification[]? Genres { get; set; }
        public Location? Thumbnail { get; set; }
        public Item[]? Items { get; set; }
        public ProductionEvent[]? Production { get; set; }
        public LabelledEntity? Language { get; set; }
        public string? Edition { get; set; }
        public Note[]? Notes { get; set; }
        
        /// <summary>
        /// The works this is part of. For an archive this is every level above the work, as a flat list,
        /// nearest first: the immediate parent is the first entry and the whole collection is the last.
        /// The entries do not have a PartOf of their own.
        /// </summary>
        public Work[]? PartOf { get; set; }
        public Work[]? Parts { get; set; }
        public Work[]? PrecededBy { get; set; }
        public Work[]? SucceededBy { get; set; }
        
        public LabelledEntity[]? Availabilities { get; set; }
        
        public int? TotalParts { get; set; }
        public int? TotalDescendentParts { get; set; }

        /// <summary>
        /// Optional extra: works that are matches on the same identifier (b number)
        /// </summary>
        public Work[]? RelatedByIdentifier { get; set; }


        public override string ToString()
        {
            return $"{Id}: {Title}";
        }

    }
}
