using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace SLSKDONET.Tests.Data;

public sealed class AppDbContextQueryFilterWarningTests
{
    [Fact]
    public void ModelCreation_DoesNotEmitRequiredNavigationWithQueryFilterWarnings()
    {
        var warnings = new List<string>();
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var options = new DbContextOptionsBuilder<SLSKDONET.Data.AppDbContext>()
            .UseSqlite(connection)
            .LogTo(
                msg => warnings.Add(msg),
                new[] { CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning })
            .Options;

        using var context = new SLSKDONET.Data.AppDbContext(options);
        _ = context.Model;

        Assert.True(
            warnings.Count == 0,
            "Unexpected EF Core query-filter navigation warnings:" + Environment.NewLine + string.Join(Environment.NewLine, warnings));
    }
}
