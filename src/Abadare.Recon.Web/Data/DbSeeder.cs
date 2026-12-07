using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Data;

/// <summary>
/// Starting data for an empty database: one System Admin profile (given a phone and PIN by BootstrapAdmin), and the
/// petty cash expense categories as placeholders until Abadare's G/L accounts are confirmed. Never overwrites data.
/// </summary>
public static class DbSeeder
{
    public static async Task SeedAsync(ReconDbContext db, ILogger logger)
    {
        if (!await db.Users.AnyAsync())
        {
            db.Users.Add(new AppUser { FullName = "System Admin", Role = UserRole.SystemAdmin });
            logger.LogWarning("Seeded the first System Admin profile. Set Bootstrap:AdminPhone and Bootstrap:AdminPin to sign in.");
        }
        if (!await db.ExpenseCategories.AnyAsync())
        {
            // G/L accounts to be confirmed with Abadare's chart of accounts (placeholders: TBC).
            string[][] cats =
            [
                ["TRANSPORT", "Transport and fuel"], ["MEALS", "Staff meals and refreshments"], ["OFFICE", "Office supplies and stationery"],
                ["REPAIRS", "Repairs and maintenance"], ["CLEANING", "Cleaning and sanitation"], ["POSTAGE", "Courier and postage"],
                ["CASUALS", "Casual labour"], ["SUNDRY", "Sundry expenses"]
            ];
            var i = 0;
            foreach (var c in cats) db.ExpenseCategories.Add(new ExpenseCategory { Code = c[0], Name = c[1], GlAccount = "TBC", SortOrder = ++i * 10 });
        }
        await db.SaveChangesAsync();
    }
}
