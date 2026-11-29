using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using KSC.MeetingManagement.Infrastructure.Persistence;

#nullable disable

namespace KSC.MeetingManagement.Infrastructure.Persistence.Migrations;

[DbContext(typeof(KscDbContext))]
[Migration("20261128101500_AddRoomFileSharePermission")]
public partial class AddRoomFileSharePermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<bool>(name: "FileSharePermissionGranted", table: "meeting_participants", type: "boolean", nullable: false, defaultValue: false);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "FileSharePermissionGranted", table: "meeting_participants");
}
