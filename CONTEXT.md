# Homework

Homework 定义教师布置的学习任务，以及学生提交和教师评审这些任务的生命周期。

## Language

**Homework**:
A learning task assigned by a Teacher to one Student. Historical assignments may group tasks for multiple students.
_Avoid_: Submission、Mistake Item

**Assignment Attachment**:
An image, reference link or published worksheet supplied by the Teacher as part of a Normal Homework or Periodic Check-In assignment. It is independent of the Student's Submission and may contain multiple ordered items.
_Avoid_: Submission Image、Annotation Document

**Question-bank Worksheet**:
An ordered selection of distinct catalog question IDs rendered into one A4 PDF. The approved file belongs to one Normal Homework assignment and remains printable independently of later catalog changes.

**Assignment Creator**:
The Teacher who assigned the Homework and may edit it while managing its Student. Only this Teacher may delete it, and only before any Student Submission exists.
_Avoid_: Reviewer、Any Managing Teacher

**Assignment Time**:
The latest successful Teacher assignment edit time, falling back to creation time
for an unedited task. Student submissions, check-ins and reviews do not reassign
the homework. The original creation time remains available for audit.

**Submission**:
Student 为完成 Homework 提交的学习成果或证明。
_Avoid_: Homework、Upload Record

**Assignment Instructions**:
Teacher 在布置 Homework 时填写、供 Student 在任务详情中查看的详情及完成要求；适用于普通作业和周期性打卡。
_Avoid_: Submission Comments、Review Comments

**Review**:
A Teacher’s feedback on a Submission follows the current Grading Scheme for Normal Homework. Teachers may revise a completed Review.
_Avoid_: Mistake Review、Storage Resolution

**Grading Scheme**:
The student-visible choice of Percentage, Points with a maximum score, or Comment Only (unscored) for Normal Homework. The Assignment Creator may change it after Submission too. Changing it after Review requires confirmation and returns the work for a new Review while preserving comments and annotations.
_Avoid_: Periodic Check-In Completion Rate、Review

**Annotation Mark**:
Teacher 在 Submission 原图上创建的一次可独立选择的勾画、笔迹或文字标记。
_Avoid_: Rendered Review Image、Review Comment

**Annotation Document**:
一张 Submission 原图当前有效的完整批注状态，由可独立选择的 Annotation Mark 组成。保存会更新当前文档，不表示批阅次数，也不保留历史整版快照。
_Avoid_: Annotation Revision、Rendered Review Image

Annotation Document 的 `document_json` 是批注权威数据。前端显示时将其叠加到 Submission 原图；批改流程不持久化合成图片。

**Periodic Check-In**:
要求 Student 在一个时间窗口内重复提交的 Homework 类型。
_Avoid_: Independent Check-In Task、Habit Context

**Daily Submission**:
Periodic Check-In 中某个 Student 在某一学习日的 Submission。
_Avoid_: Homework Detail、Upload Record

**Vocabulary Plan Homework**:
历史上引用 Vocabulary Learning Plan 的作业类型，只为审计保留。背单词已作为独立日常任务持续进行；不再创建该类型，不进入作业查询、数量统计或分页（ADR-0024）。
_Avoid_: Plan Progress、Check-In Statistics、Daily Submission

## Mistake re-practice

A learner or an authorized teacher assigns a printable **MistakeRepractice** homework to one student. The **saved list** is the composition draft for one owner, learner and subject. A **paper** is the immutable published PDF. A **return** is the set of student photos for a paper: at least one per page, plus any **extra sheets** (补充照片) without a recognized page code. A **confirmed result** is the current decision for a whole catalog question, effective at the submission time after one authorized confirmation. Read the [operation and storage contract](docs/modules/Homework/Repractice.md).

**Marking Question** is the complete question within a submission. It owns all identified responses and can reference several photos. One confirmed error, incomplete response or visible blank qualifies a complete question for admission. A returned practice paper never creates a new mistake.

## Image ownership

Exercita owns assignment images, ordinary and daily submission originals, and re-practice return photos including their drafts, derivatives and retirement. Annotation documents refer to stable keys. Studia remains the learner history provider.
