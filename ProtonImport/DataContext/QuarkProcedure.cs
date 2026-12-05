using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ProtonImport.DataContext;

/// <summary>
/// Source code of one Quark procedure (Proton's procedural language), imported from its
/// prog.### / prog#.### file. Attributes.Quark holds the Id of the procedure that calculates
/// a calculated attribute.
/// </summary>
public partial class QuarkProcedure
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; }

    [Column(TypeName = "varchar(max)")]
    public required string Source { get; set; }
}
