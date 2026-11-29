using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Web.Security;

namespace SecurityPolicy.UnitTests;

public sealed class DocumentFileValidatorTests
{
    private const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    [Fact]
    public void AcceptsWellFormedPdfAndReturnsCanonicalType()
    {
        FileValidationResult result = Validate(Pdf(), "Policy.PDF", "application/pdf");
        Assert.True(result.IsValid, result.Error);
        Assert.Equal("application/pdf", result.CanonicalContentType);
        Assert.Equal("Policy.pdf", result.SafeFileName);
    }

    [Fact]
    public void AcceptsDocxPackageEvenWithGenericDeclaredType()
    {
        FileValidationResult result = Validate(Docx(), "guide.docx", "application/octet-stream");
        Assert.True(result.IsValid, result.Error);
        Assert.Equal(DocxType, result.CanonicalContentType);
    }

    [Theory]
    [InlineData("readme.txt", "text/plain")]
    [InlineData("payload.exe", "application/octet-stream")]
    [InlineData("old.doc", "application/msword")]
    [InlineData("policy.pdf", "text/html")]
    public void RejectsUnsupportedExtensionsAndMismatchedDeclaredTypes(string name, string type) =>
        Assert.False(Validate(Pdf(), name, type).IsValid);

    [Fact]
    public void RejectsContentThatDoesNotMatchTheExtension()
    {
        Assert.False(Validate(Docx(), "really-a-zip.pdf", "application/pdf").IsValid);
        Assert.False(Validate(Pdf(), "really-a-pdf.docx", DocxType).IsValid);
        Assert.False(Validate(Encoding.ASCII.GetBytes("%PDF-1.7 truncated document without the end marker............................"), "t.pdf", null).IsValid);
    }

    [Fact]
    public void RejectsMacroEnabledAndIncompleteWordPackages()
    {
        Assert.Contains("Macro", Validate(Docx(macro: true), "m.docx", DocxType).Error, StringComparison.Ordinal);
        Assert.False(Validate(Docx(document: false), "d.docx", DocxType).IsValid);
        Assert.False(Validate(Docx(entry: "../evil.xml"), "t.docx", DocxType).IsValid);
    }

    [Fact]
    public void RejectsZipBombStyleCompressionRatios()
    {
        Assert.Contains("unsafe size", Validate(Docx(bomb: true), "bomb.docx", DocxType).Error, StringComparison.Ordinal);
    }

    private static FileValidationResult Validate(byte[] bytes, string name, string? type)
    {
        using var stream = new MemoryStream(bytes);
        return DocumentFileValidator.Validate(stream, name, type);
    }

    private static byte[] Pdf() => Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n");

    private static byte[] Docx(bool macro = false, bool document = true, string? entry = null, bool bomb = false)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            string main = macro ? "application/vnd.ms-word.document.macroEnabled.main+xml"
                : "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
            Write(zip, "[Content_Types].xml", $"<Types><Override PartName=\"/word/document.xml\" ContentType=\"{main}\"/></Types>");
            if (document) { Write(zip, "word/document.xml", "<w:document/>"); }
            if (entry is not null) { Write(zip, entry, "x"); }
            if (bomb) { Write(zip, "word/media/fill.bin", new string('A', 8 * 1024 * 1024)); }
        }

        return buffer.ToArray();
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.SmallestSize).Open());
        writer.Write(text);
    }
}

public sealed class FileNameSanitizerTests
{
    [Theory]
    [InlineData("..\\..\\windows\\system32\\evil.pdf", "evil.pdf")]
    [InlineData("../../etc/passwd.pdf", "passwd.pdf")]
    [InlineData("a<b>c:d\"e|f?g*h.pdf", "a_b_c_d_e_f_g_h.pdf")]
    [InlineData("  spaced    out  .DOCX", "spaced out.docx")]
    [InlineData("CON.pdf", "_CON.pdf")]
    [InlineData(".pdf", "document.pdf")]
    [InlineData("", "document")]
    [InlineData("new\r\nline.pdf", "new__line.pdf")]
    public void ProducesSafeDisplayNames(string input, string expected) =>
        Assert.Equal(expected, FileNameSanitizer.Sanitize(input));

    [Fact]
    public void LimitsLengthButKeepsTheExtension()
    {
        string name = FileNameSanitizer.Sanitize(new string('x', 500) + ".pdf");
        Assert.Equal(200, name.Length);
        Assert.EndsWith(".pdf", name, StringComparison.Ordinal);
    }
}

public sealed class DocumentAccessPolicyTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid EmployeeRole = Guid.NewGuid();
    private static readonly AccessSubject Employee = new(UserId, false, [EmployeeRole]);
    private static readonly AccessSubject Administrator = new(Guid.NewGuid(), true, []);

    [Theory]
    [InlineData(DocumentClassification.Public, DocumentAccessLevel.Download)]
    [InlineData(DocumentClassification.Internal, DocumentAccessLevel.Download)]
    [InlineData(DocumentClassification.Confidential, DocumentAccessLevel.None)]
    [InlineData(DocumentClassification.Restricted, DocumentAccessLevel.None)]
    public void DefaultsDependOnClassification(DocumentClassification classification, DocumentAccessLevel expected) =>
        Assert.Equal(expected, DocumentAccessPolicy.Evaluate(Doc(classification), [], Employee));

    [Fact]
    public void RoleGrantsApplyToConfidentialButNotRestricted()
    {
        Document confidential = Doc(DocumentClassification.Confidential);
        Document restricted = Doc(DocumentClassification.Restricted);
        Assert.Equal(DocumentAccessLevel.View, DocumentAccessPolicy.Evaluate(confidential,
            [DocumentPermission.ForRole(confidential.Id, EmployeeRole, DocumentAccessLevel.View, OwnerId, DateTimeOffset.UtcNow)], Employee));
        Assert.Equal(DocumentAccessLevel.None, DocumentAccessPolicy.Evaluate(restricted,
            [DocumentPermission.ForRole(restricted.Id, EmployeeRole, DocumentAccessLevel.Download, OwnerId, DateTimeOffset.UtcNow)], Employee));
        Assert.Equal(DocumentAccessLevel.Download, DocumentAccessPolicy.Evaluate(restricted,
            [DocumentPermission.ForUser(restricted.Id, UserId, DocumentAccessLevel.Download, OwnerId, DateTimeOffset.UtcNow)], Employee));
    }

    [Fact]
    public void GrantsForOtherPrincipalsDoNotApply()
    {
        Document doc = Doc(DocumentClassification.Confidential);
        Assert.Equal(DocumentAccessLevel.None, DocumentAccessPolicy.Evaluate(doc,
        [
            DocumentPermission.ForUser(doc.Id, Guid.NewGuid(), DocumentAccessLevel.Download, OwnerId, DateTimeOffset.UtcNow),
            DocumentPermission.ForRole(doc.Id, Guid.NewGuid(), DocumentAccessLevel.Download, OwnerId, DateTimeOffset.UtcNow)
        ], Employee));
    }

    [Fact]
    public void AdministratorsManageEverythingAndArchivedDocumentsAreHiddenFromOthers()
    {
        Document doc = Doc(DocumentClassification.Public);
        doc.Archive(DateTimeOffset.UtcNow);
        Assert.Equal(DocumentAccessLevel.Manage, DocumentAccessPolicy.Evaluate(doc, [], Administrator));
        Assert.Equal(DocumentAccessLevel.None, DocumentAccessPolicy.Evaluate(doc,
            [DocumentPermission.ForUser(doc.Id, UserId, DocumentAccessLevel.Download, OwnerId, DateTimeOffset.UtcNow)], Employee));
        Assert.Equal(DocumentAccessLevel.None, DocumentAccessPolicy.Evaluate(doc, [], new AccessSubject(OwnerId, false, [])));
    }

    [Fact]
    public void OwnersCanDownloadTheirRestrictedDocuments() =>
        Assert.Equal(DocumentAccessLevel.Download,
            DocumentAccessPolicy.Evaluate(Doc(DocumentClassification.Restricted), [], new AccessSubject(OwnerId, false, [])));

    [Fact]
    public void QueryFilterMatchesTheSingleDocumentRules()
    {
        var documents = new[]
        {
            Doc(DocumentClassification.Public), Doc(DocumentClassification.Confidential), Doc(DocumentClassification.Restricted)
        };
        var visible = DocumentAccessPolicy.FilterReadable(documents.AsQueryable(), Employee).ToList();
        Assert.Equal([documents[0]], visible);
        Assert.Equal(3, DocumentAccessPolicy.FilterReadable(documents.AsQueryable(), Administrator).Count());
    }

    private static Document Doc(DocumentClassification classification) =>
        new("Fictional policy", null, Guid.NewGuid(), OwnerId, classification, DateTimeOffset.UtcNow);
}

public sealed class DomainRuleTests
{
    [Fact]
    public void ArchivedDocumentsRejectNewVersionsAndCanBeRestored()
    {
        var doc = new Document("Title", null, Guid.NewGuid(), Guid.NewGuid(), DocumentClassification.Internal, DateTimeOffset.UtcNow);
        doc.Archive(DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => doc.AddVersion(1, "a.pdf", new string('a', 32), "application/pdf", 10,
            new string('0', 64), Guid.NewGuid(), null, DateTimeOffset.UtcNow));
        doc.Restore(DateTimeOffset.UtcNow);
        DocumentVersion version = doc.AddVersion(1, "a.pdf", new string('a', 32), "application/pdf", 10, new string('A', 64), Guid.NewGuid(), null, DateTimeOffset.UtcNow);
        Assert.Equal(version.Id, doc.CurrentVersionId);
        Assert.Equal(new string('a', 64), version.Sha256);
    }

    [Fact]
    public void InvalidDocumentAndVersionValuesAreRejected()
    {
        Assert.ThrowsAny<ArgumentException>(() => new Document(" ", null, Guid.NewGuid(), Guid.NewGuid(), DocumentClassification.Internal, DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => new Document("T", null, Guid.Empty, Guid.NewGuid(), DocumentClassification.Internal, DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => new Document("T", null, Guid.NewGuid(), Guid.NewGuid(), (DocumentClassification)42, DateTimeOffset.UtcNow));
        var doc = new Document("T", null, Guid.NewGuid(), Guid.NewGuid(), DocumentClassification.Internal, DateTimeOffset.UtcNow);
        Assert.ThrowsAny<ArgumentException>(() => doc.AddVersion(0, "a.pdf", "id", "application/pdf", 1, new string('0', 64), Guid.NewGuid(), null, DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => doc.AddVersion(1, "a.pdf", "id", "application/pdf", 1, "not-a-hash", Guid.NewGuid(), null, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void PermissionsOnlyGrantViewOrDownload() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DocumentPermission.ForUser(Guid.NewGuid(), Guid.NewGuid(), DocumentAccessLevel.Manage, Guid.NewGuid(), DateTimeOffset.UtcNow));

    [Fact]
    public void SessionsExpireAbsolutelyIdleAndOnRevocation()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var session = new UserSession(Guid.NewGuid(), new byte[32], "stamp", now, TimeSpan.FromHours(8));
        Assert.True(session.IsUsable(now.AddMinutes(10), TimeSpan.FromMinutes(30)));
        Assert.False(session.IsUsable(now.AddMinutes(31), TimeSpan.FromMinutes(30)));
        Assert.False(session.IsUsable(now.AddHours(9), TimeSpan.FromDays(1)));
        session.Revoke(now, "logout");
        Assert.False(session.IsUsable(now, TimeSpan.FromMinutes(30)));
        Assert.Throws<ArgumentException>(() => new UserSession(Guid.NewGuid(), new byte[16], "s", now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void AuditRecordsTruncateOversizedValues()
    {
        var log = new AuditLog("x", AuditOutcome.Success, DateTimeOffset.UtcNow, null, new string('e', 400), null, null, null, null,
            new Dictionary<string, string?> { ["k"] = new string('v', 2000) });
        Assert.Equal(256, log.ActorEmail!.Length);
        Assert.Equal(500, log.Metadata!["k"]!.Length);
    }

    [Fact]
    public void UserNamesAreValidatedAndOnlyKnownRolesExist()
    {
        Assert.ThrowsAny<ArgumentException>(() => ApplicationUser.CreatePending("a@example.test", " ", "Last", DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => ApplicationUser.CreatePending("a@example.test", new string('n', 101), "Last", DateTimeOffset.UtcNow));
        Assert.Equal(AccountStatus.PendingActivation, ApplicationUser.CreatePending("a@example.test", "A", "B", DateTimeOffset.UtcNow).Status);
        Assert.True(SystemRoles.IsKnown("Administrator"));
        Assert.False(SystemRoles.IsKnown("administrator"));
        Assert.False(SystemRoles.IsKnown("Root"));
    }
}

public sealed class EmailTemplateTests
{
    private static readonly IOptions<ApplicationOptions> Options =
        Microsoft.Extensions.Options.Options.Create(new ApplicationOptions { PublicBaseUrl = "https://localhost:7001" });

    [Fact]
    public void InvitationIsEncodedBrandedAndHasPlainTextAlternative()
    {
        var links = new AppLinks(Options);
        var templates = new EmailTemplates(Options, links);
        string link = links.AcceptInvitation(Guid.Parse("11111111-1111-1111-1111-111111111111"), "tok+en/=");
        var message = templates.Invitation("e@example.test", "<script>alert(1)</script>", link, DateTimeOffset.UtcNow.AddDays(3));

        Assert.DoesNotContain("<script>", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("#C00020", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("https://localhost:7001/Account/AcceptInvitation?userId=11111111-1111-1111-1111-111111111111&token=tok%2Ben%2F%3D", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("expires", message.TextBody, StringComparison.Ordinal);
        Assert.Equal("invitation", message.Category);
    }

    [Fact]
    public void AllTemplatesProduceHtmlAndText()
    {
        var links = new AppLinks(Options);
        var templates = new EmailTemplates(Options, links);
        var now = DateTimeOffset.UtcNow;
        foreach (var message in new[]
        {
            templates.EmailVerification("e@example.test", "Ann", links.ConfirmEmail(Guid.NewGuid(), "t"), now),
            templates.PasswordReset("e@example.test", "Ann", links.ResetPassword(Guid.NewGuid(), "t"), now),
            templates.PasswordChanged("e@example.test", "Ann", now),
            templates.AccountStatusChanged("e@example.test", "Ann", activated: false, now),
            templates.AccountStatusChanged("e@example.test", "Ann", activated: true, now),
            templates.DiagnosticTest("e@example.test", "admin@example.test", now)
        })
        {
            Assert.StartsWith("<!DOCTYPE html>", message.HtmlBody, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(message.TextBody));
            Assert.False(string.IsNullOrWhiteSpace(message.Subject));
        }
    }

    [Theory]
    [InlineData("https://localhost:7001", true)]
    [InlineData("http://localhost:7001", false)]
    [InlineData("https://localhost:7001/app", false)]
    [InlineData("", false)]
    public void PublicBaseUrlMustBeAnHttpsOrigin(string url, bool valid) =>
        Assert.Equal(valid, ApplicationOptions.IsValidPublicBaseUrl(new ApplicationOptions { PublicBaseUrl = url }));
}

public sealed class SafeRedirectTests
{
    [Theory]
    [InlineData("/Documents?search=x", "/Documents?search=x")]
    [InlineData("https://evil.example/", "/Dashboard")]
    [InlineData("//evil.example", "/Dashboard")]
    [InlineData("/\\evil.example", "/Dashboard")]
    [InlineData("javascript:alert(1)", "/Dashboard")]
    [InlineData("/Account/Logout", "/Dashboard")]
    [InlineData(null, "/Dashboard")]
    public void OnlyLocalPathsAreAccepted(string? returnUrl, string expected)
    {
        var context = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        Assert.Equal(expected, SafeRedirect.Resolve(new UrlHelper(context), returnUrl));
    }
}
