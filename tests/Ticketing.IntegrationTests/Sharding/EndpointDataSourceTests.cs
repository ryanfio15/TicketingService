using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>Every endpoint says which database it works on.</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class EndpointDataSourceTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Endpoints_AllOfThem_DeclareWhereTheirDataIs()
    {
        await using var factory = new TicketingApiFactory();
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;

        var actions = factory.Services
            .GetRequiredService<IActionDescriptorCollectionProvider>()
            .ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .Where(action => action.ControllerTypeInfo.Assembly == typeof(DataOnAttribute).Assembly)
            .ToList();

        actions.Count.ShouldBeGreaterThan(50);

        foreach (var action in actions)
        {
            var name = $"{action.ControllerName}.{action.ActionName}";
            var data = action.EndpointMetadata.OfType<DataOnAttribute>().LastOrDefault();

            data.ShouldNotBeNull($"{name} needs a [DataOn], or it only ever finds the first shard's data");

            if (data.Source == DataSource.RouteId)
            {
                action.AttributeRouteInfo!.Template!.ShouldContain(
                    $"{{{data.Path}:guid}}", customMessage: $"{name} is routed by a parameter it lacks");
            }

            if (data.Source == DataSource.BodyId)
            {
                action.Parameters.ShouldContain(
                    parameter => parameter.BindingInfo!.BindingSource!.Id == "Body",
                    $"{name} is routed by a body it does not take");
            }
        }
    }
}
