using MedFinder.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MedFinder.src.Data.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261114120000_Analytics")]
    public partial class Analytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // محافظة الطلب (بتتعبّى للطلبات القديمة عند أول تشغيل بعد التحديث)
            migrationBuilder.AddColumn<string>(
                name: "Governorate",
                table: "DrugRequests",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_DrugRequests_CreatedAt",
                table: "DrugRequests",
                column: "CreatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "IX_DrugRequests_CreatedAt", table: "DrugRequests");
            migrationBuilder.DropColumn(name: "Governorate", table: "DrugRequests");
        }
    }
}
