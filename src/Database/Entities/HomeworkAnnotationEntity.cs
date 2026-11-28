using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_annotation")]
public class HomeworkAnnotationEntity
{
    [Key, Column("id")]
    public Guid Id { get; set; }
    [Column("homework_id")]
    public Guid HomeworkId { get; set; }
    [Column("source_image_path")]
    public string SourceImagePath { get; set; } = string.Empty;
    [Column("document_json", TypeName = "jsonb")]
    public string DocumentJson { get; set; } = "{\"version\":1,\"marks\":[]}";
    [Column("edit_token")]
    public Guid EditToken { get; set; }
    [Column("updated_by")]
    public Guid? UpdatedBy { get; set; }
    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
    public HomeworkEntity Homework { get; set; } = null!;
}
