using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace Factos.Data.Migrations.MySql
{
    /// <inheritdoc />
    public partial class En16931Codes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "unit_code",
                table: "units",
                type: "varchar(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "tax_category_code",
                table: "tax_types",
                type: "varchar(4)",
                maxLength: 4,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "tax_exemption_reason",
                table: "tax_types",
                type: "varchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "factos_api_audit_logs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    api_client_id = table.Column<int>(type: "int", nullable: false),
                    company_id = table.Column<int>(type: "int", nullable: false),
                    method = table.Column<string>(type: "varchar(10)", maxLength: 10, nullable: false),
                    path = table.Column<string>(type: "varchar(255)", maxLength: 255, nullable: false),
                    status = table.Column<int>(type: "int", nullable: false),
                    resource_id = table.Column<long>(type: "bigint", nullable: true),
                    idempotency_key = table.Column<string>(type: "varchar(255)", maxLength: 255, nullable: true),
                    request_hash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true),
                    response = table.Column<string>(type: "longtext", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_factos_api_audit_logs", x => x.id);
                    table.ForeignKey(
                        name: "FK_factos_api_audit_logs_companies_company_id",
                        column: x => x.company_id,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_factos_api_audit_logs_factos_api_clients_api_client_id",
                        column: x => x.api_client_id,
                        principalTable: "factos_api_clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_factos_api_audit_logs_api_client_id_idempotency_key",
                table: "factos_api_audit_logs",
                columns: new[] { "api_client_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_factos_api_audit_logs_company_id",
                table: "factos_api_audit_logs",
                column: "company_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "factos_api_audit_logs");

            migrationBuilder.DropColumn(
                name: "unit_code",
                table: "units");

            migrationBuilder.DropColumn(
                name: "tax_category_code",
                table: "tax_types");

            migrationBuilder.DropColumn(
                name: "tax_exemption_reason",
                table: "tax_types");
        }
    }
}
