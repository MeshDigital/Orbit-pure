using Microsoft.EntityFrameworkCore.Metadata;
using SLSKDONET.Data;
using Xunit;

namespace SLSKDONET.Tests.Data;

[Collection(NonParallelCollection.Name)]
public class AppDbContextMemoryTests
{
    [Fact]
    public void RepeatedParameterlessConstruction_ReusesSingleCompiledModel_NoServiceProviderLeak()
    {
        using var scope = new FreshDatabaseScope();

        IModel? firstModel = null;
        for (int i = 0; i < 30; i++)
        {
            using var ctx = new AppDbContext();
            var model = ctx.Model;
            if (firstModel is null)
                firstModel = model;
            else
                Assert.Same(firstModel, model);
        }
    }
}
