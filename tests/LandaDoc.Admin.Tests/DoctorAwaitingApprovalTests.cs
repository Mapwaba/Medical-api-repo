using LandaDoc.Admin.Data;
using LandaDoc.Admin.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace LandaDoc.Admin.Tests;

// A doctor who registers themselves rings the admins' bell; the bell lists those still waiting
public class DoctorAwaitingApprovalTests
{
    private readonly AdminDbContext _db = new(new DbContextOptionsBuilder<AdminDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();

    private DoctorProfileService Service => new(_db, _bus);

    private static CreateDoctorProfileRequest Request(string first, string last) =>
        new(Guid.NewGuid(), first, last, "Generalist", null, null, [], 20m, null);

    [Fact]
    public async Task A_self_registered_doctor_tells_the_admins_they_are_waiting()
    {
        var result = await Service.CreateAsync(Request("Bruce", "Maz"));

        await _bus.Received(1).Publish(Arg.Is<DoctorAwaitingApprovalEvent>(e =>
            e.DoctorProfileId == result.Profile!.Id && e.FirstName == "Bruce" && e.LastName == "Maz"));
    }

    [Fact]
    public async Task A_doctor_created_by_an_admin_goes_live_without_ringing()
    {
        await Service.CreateAsync(Request("Bruce", "Maz"), autoApprove: true);

        await _bus.DidNotReceive().Publish(Arg.Any<DoctorAwaitingApprovalEvent>());
    }

    [Fact]
    public async Task The_bell_lists_only_waiting_doctors_longest_wait_first()
    {
        var service = Service;
        var first = (await service.CreateAsync(Request("Anne", "Kabila"))).Profile!;
        var approved = (await service.CreateAsync(Request("Paul", "Ilunga"))).Profile!;
        var second = (await service.CreateAsync(Request("Marie", "Tshala"))).Profile!;
        first.CreatedAt = DateTime.UtcNow.AddHours(-3);
        second.CreatedAt = DateTime.UtcNow.AddHours(-1);
        await _db.SaveChangesAsync();
        await service.ApproveAsync(approved.Id);

        var pending = await service.GetPendingAsync();

        Assert.Equal([first.Id, second.Id], pending.Select(d => d.Id));
        Assert.All(pending, d => Assert.NotEqual(approved.Id, d.Id));
    }
}
