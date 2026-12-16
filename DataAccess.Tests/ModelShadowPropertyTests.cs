using DataAccess.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NUnit.Framework;

namespace DataAccess.Tests;

/// <summary>
/// Guards against EF Core shadow properties. A relationship with no foreign-key
/// mapping (for example a collection such as OrgCustomer.CustomerAdvanceAccounts
/// with no matching reference on the dependent) makes EF invent a column named
/// after the principal, such as "MtblLedgerGkey". That column does not exist in
/// the database, so every query on the table fails with "Invalid column name".
/// The model is built here without connecting to a database.
/// </summary>
[TestFixture]
public class ModelShadowPropertyTests
{
    [Test]
    public void MijmsContext_model_has_no_shadow_properties()
    {
        var options = new DbContextOptionsBuilder<MijmsContext>()
            .UseSqlServer("Server=.;Database=mijms;Trusted_Connection=True;TrustServerCertificate=True;")
            .Options;

        using var context = new MijmsContext(options);

        var shadowProperties = context.Model
            .GetEntityTypes()
            .SelectMany(entity => entity.GetProperties()
                .Where(property => property.IsShadowProperty())
                .Select(property => $"{entity.Name}.{property.Name}"))
            .OrderBy(name => name)
            .ToList();

        Assert.That(
            shadowProperties,
            Is.Empty,
            "EF created shadow columns that do not exist in the database. " +
            "Add the missing relationship mapping (HasOne/HasMany with HasForeignKey) " +
            "for each one: " + string.Join(", ", shadowProperties));
    }
}
