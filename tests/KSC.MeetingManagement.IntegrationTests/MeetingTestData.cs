using KSC.MeetingManagement.Application.Committees;
using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Meetings;
using KSC.MeetingManagement.Domain.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace KSC.MeetingManagement.IntegrationTests;

internal static class MeetingTestData
{
    public static Guid AddCommittee(IServiceProvider services, Tenant tenant, params Guid[] secretaryUserIds)
    {
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().SetTenant(tenant);
        var committee = new Committee(Guid.NewGuid(), tenant.Id, "Test committee", null);
        foreach (var userId in secretaryUserIds.Distinct())
        {
            committee.AddMember(userId, CommitteeRole.Secretary);
        }
        var repository = scope.ServiceProvider.GetRequiredService<ICommitteeRepository>();
        repository.AddAsync(committee, CancellationToken.None).GetAwaiter().GetResult();
        repository.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
        return committee.Id;
    }
}
