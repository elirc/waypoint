using Waypoint.Domain.Common;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.UnitTests.Foundation;

/// <summary>Domain-level guards added after the independent review (journal chapter 91).</summary>
public sealed class ReviewFindingUnitTests
{
    [Fact]
    public void A_workers_login_link_cannot_be_moved_to_another_login()
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.EorEmployee, "Lukas", "Weber", "lukas@example.test", "DE", "Engineer", new Money(80_000m, "EUR"), PayBasis.Annual);
        var lukas = Guid.NewGuid();
        worker.LinkUser(lukas);
        worker.LinkUser(lukas); // idempotent for the same login

        Assert.Equal("worker_already_linked", Assert.Throws<DomainException>(() => worker.LinkUser(Guid.NewGuid())).Code);
        Assert.Equal(lukas, worker.UserId);
    }

    [Theory]
    [InlineData("application/pdf", true)]
    [InlineData("image/png", true)]
    [InlineData("image/jpeg", true)]
    [InlineData("text/html", false)] // F6: was accepted for contractor-invoice attachments
    [InlineData("text/csv", false)]
    [InlineData("text/plain", false)]
    public void Only_documents_and_images_can_be_uploaded_as_evidence(string contentType, bool allowed) =>
        Assert.Equal(allowed, StoredFile.UploadableDocumentTypes.Contains(contentType));
}
