using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_attachment")]
public class HomeworkAttachmentEntity
{
    [Key, Column("id")] public Guid Id { get; set; }
    [Column("homework_id")] public Guid HomeworkId { get; set; }
    [Column("kind"), MaxLength(10)] public string Kind { get; set; } = "image";
    [Column("image_path")] public string? ImagePath { get; set; }
    [Column("url")] public string? Url { get; set; }
    [Column("display_name")] public string? DisplayName { get; set; }
    [Column("sort_order")] public int SortOrder { get; set; }
}
