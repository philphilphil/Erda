using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Erda.Core.Data.Migrations;

/// <inheritdoc />
public partial class AddMailbox : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Mail",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Direction = table.Column<string>(type: "TEXT", nullable: false),
                Status = table.Column<string>(type: "TEXT", nullable: false),
                Trust = table.Column<string>(type: "TEXT", nullable: false),
                UnverifiedOwner = table.Column<bool>(type: "INTEGER", nullable: false),
                Automated = table.Column<bool>(type: "INTEGER", nullable: false),
                EnvelopeFrom = table.Column<string>(type: "TEXT", nullable: false),
                EnvelopeTo = table.Column<string>(type: "TEXT", nullable: false),
                FromHeader = table.Column<string>(type: "TEXT", nullable: true),
                FromAddress = table.Column<string>(type: "TEXT", nullable: true),
                ReplyTo = table.Column<string>(type: "TEXT", nullable: true),
                To = table.Column<string>(type: "TEXT", nullable: true),
                Subject = table.Column<string>(type: "TEXT", nullable: true),
                TextBody = table.Column<string>(type: "TEXT", nullable: true),
                MessageId = table.Column<string>(type: "TEXT", nullable: true),
                InReplyTo = table.Column<string>(type: "TEXT", nullable: true),
                References = table.Column<string>(type: "TEXT", nullable: true),
                DateHeader = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ProcessingStartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                SentAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                Summary = table.Column<string>(type: "TEXT", nullable: true),
                Error = table.Column<string>(type: "TEXT", nullable: true),
                Note = table.Column<string>(type: "TEXT", nullable: true),
                SkipReason = table.Column<string>(type: "TEXT", nullable: true),
                LimitedNoticeSent = table.Column<bool>(type: "INTEGER", nullable: false),
                TooComplex = table.Column<bool>(type: "INTEGER", nullable: false),
                AttachmentCount = table.Column<int>(type: "INTEGER", nullable: false),
                RawFileName = table.Column<string>(type: "TEXT", nullable: true),
                RawBytes = table.Column<long>(type: "INTEGER", nullable: false),
                Sha256 = table.Column<string>(type: "TEXT", nullable: true),
                RetryKey = table.Column<string>(type: "TEXT", nullable: true),
                AttachmentsJson = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Mail", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "MailDrafts",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Status = table.Column<string>(type: "TEXT", nullable: false),
                Code = table.Column<string>(type: "TEXT", nullable: false),
                Recipients = table.Column<string>(type: "TEXT", nullable: false),
                Subject = table.Column<string>(type: "TEXT", nullable: false),
                Body = table.Column<string>(type: "TEXT", nullable: false),
                InReplyTo = table.Column<string>(type: "TEXT", nullable: true),
                References = table.Column<string>(type: "TEXT", nullable: true),
                ReplyToMailId = table.Column<long>(type: "INTEGER", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                DecidedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                SentMailId = table.Column<long>(type: "INTEGER", nullable: true),
                Error = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MailDrafts", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Mail_Direction_CreatedAtUtc",
            table: "Mail",
            columns: new[] { "Direction", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Mail_Direction_Status_Id",
            table: "Mail",
            columns: new[] { "Direction", "Status", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_Mail_RetryKey",
            table: "Mail",
            column: "RetryKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Mail_Sha256",
            table: "Mail",
            column: "Sha256",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MailDrafts_Code",
            table: "MailDrafts",
            column: "Code",
            unique: true,
            filter: "\"Status\" = 'pending'");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Mail");

        migrationBuilder.DropTable(
            name: "MailDrafts");
    }
}
