using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace Exercita.Database.Entities;

[Table("homework_practice")]
public sealed class PracticeDocument
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("student_id")] public string StudentId { get; set; } = "";
    [Column("subject")] public int Subject { get; set; }
    [Column("owner")] public string Owner { get; set; } = "";
    [Column("kind")] public string Kind { get; set; } = "";
    [Column("state")] public string State { get; set; } = "";
    [Column("version"), ConcurrencyCheck] public int Version { get; set; }
    [Column("due")] public DateTimeOffset? Due { get; set; }
    [Column("payload", TypeName="jsonb")] public string Payload { get; set; } = "{}";

    public T Read<T>() => JsonSerializer.Deserialize<T>(Payload, JsonSerializerOptions.Web)!;
    public void Write<T>(T value)
    {
        Payload = JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
        Version++;
    }
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS homework_practice (
            id uuid PRIMARY KEY, student_id text NOT NULL, subject int NOT NULL, owner text NOT NULL,
            kind text NOT NULL, state text NOT NULL, version int NOT NULL, due timestamptz, payload jsonb NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ix_practice_owner ON homework_practice(student_id,subject,owner) WHERE kind='list';
        CREATE INDEX IF NOT EXISTS ix_practice_queue ON homework_practice(kind,state,due);
        CREATE INDEX IF NOT EXISTS ix_practice_student ON homework_practice(student_id,subject,kind);
        """;
}
