using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Modules.Auth.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class UserLabelsCheckEach : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_labels",
                schema: "auth",
                table: "users");

            // The old check let an empty entry and one holding a space through. The app never wrote either and no rule can
            // name one, so they are taken out first: the new check then holds for every row and cannot fail. NOT VALID
            // would skip old rows here, but refuse every later update of one, a sign in included.
            migrationBuilder.Sql("""
                UPDATE auth.users
                SET labels = ARRAY(SELECT entry FROM unnest(labels) WITH ORDINALITY AS l (entry, place) WHERE entry ~ '^[a-z0-9][a-z0-9_-]{0,35}$' ORDER BY place)
                WHERE labels <> string_to_array(array_to_string(labels, ' '), ' ')
                   OR array_to_string(labels, ' ') !~ '^([a-z0-9][a-z0-9_-]{0,35}( [a-z0-9][a-z0-9_-]{0,35})*)?$';
                """);

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_labels",
                schema: "auth",
                table: "users",
                sql: "cardinality(labels) <= 20 AND array_position(labels, NULL) IS NULL AND labels = string_to_array(array_to_string(labels, ' '), ' ') AND array_to_string(labels, ' ') ~ '^([a-z0-9][a-z0-9_-]{0,35}( [a-z0-9][a-z0-9_-]{0,35})*)?$'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_labels",
                schema: "auth",
                table: "users");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_labels",
                schema: "auth",
                table: "users",
                sql: "cardinality(labels) <= 20 AND array_position(labels, NULL) IS NULL AND array_to_string(labels, ' ') ~ '^([a-z0-9][a-z0-9_-]{0,35}( |$))*$'");
        }
    }
}
