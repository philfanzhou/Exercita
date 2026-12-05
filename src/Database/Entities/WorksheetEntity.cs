using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_worksheet")]
public sealed class WorksheetEntity
{
    [Key, Column("id")] public Guid Id { get; set; }
    [Column("teacher_id")] public Guid TeacherId { get; set; }
    [Column("student_id")] public Guid StudentId { get; set; }
    [Column("subject")] public int Subject { get; set; }
    [Column("title")] public string Title { get; set; } = "";
    [Column("question_ids")] public Guid[] QuestionIds { get; set; } = [];
    [Column("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    [Column("byte_length")] public int ByteLength { get; set; }
    [Column("publication_hash")] public string? PublicationHash { get; set; }
    public string ObjectKey => $"homework/worksheets/{Id:D}.pdf";
}
