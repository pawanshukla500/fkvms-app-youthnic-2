using System;
using System.IO;
using Xunit;

namespace Youthnic.LookupApi.Tests;

public class LegalPagesTests
{
    [Theory]
    [InlineData("privacy-policy.html")]
    [InlineData("terms-and-conditions.html")]
    [InlineData("data-deletion.html")]
    public void LegalPage_ContainsBusinessIdentityContactAndCopyright(string fileName)
    {
        var html = ReadWebFile(fileName);

        Assert.Contains("VB EXPORT", html);
        Assert.Contains("pawan@youthnic.shop", html);
        Assert.Contains("All rights reserved", html);
        Assert.DoesNotContain("Lorem ipsum", html);
        Assert.DoesNotContain("TODO", html);
    }

    [Fact]
    public void PrivacyPolicy_CoversWhatsAppMetaRetentionAndDeletion()
    {
        var html = ReadWebFile("privacy-policy.html");

        Assert.Contains("WhatsApp Business Platform", html);
        Assert.Contains("Meta", html);
        Assert.Contains("Data retention", html);
        Assert.Contains("Data deletion requests", html);
        Assert.Contains("STOP", html);
        Assert.Contains("/data-deletion", html);
    }

    [Fact]
    public void Terms_CoverWhatsAppConsentOptOutAndGoverningLaw()
    {
        var html = ReadWebFile("terms-and-conditions.html");

        Assert.Contains("WhatsApp Business communications", html);
        Assert.Contains("opted in", html);
        Assert.Contains("STOP", html);
        Assert.Contains("laws of India", html);
        Assert.Contains("/privacy-policy", html);
    }

    [Fact]
    public void DataDeletion_ProvidesActionableInstructions()
    {
        var html = ReadWebFile("data-deletion.html");

        Assert.Contains("WhatsApp Data Deletion Request", html);
        Assert.Contains("full international format", html);
        Assert.Contains("30 days", html);
        Assert.Contains("Meta/WhatsApp", html);
    }

    [Fact]
    public void HomePage_LinksLegalPagesAndShowsVbExportFooter()
    {
        var html = ReadWebFile("index.html");

        Assert.Contains("&copy; 2026 VB EXPORT. All rights reserved.", html);
        Assert.Contains("href=\"/privacy-policy\"", html);
        Assert.Contains("href=\"/terms-and-conditions\"", html);
        Assert.Contains("href=\"/data-deletion\"", html);
        Assert.Contains("mailto:pawan@youthnic.shop", html);

        var mainCloseTags = html.Split("</main>").Length - 1;
        Assert.Equal(1, mainCloseTags);
    }

    [Fact]
    public void Api_MapsCleanPublicLegalRoutes()
    {
        var program = File.ReadAllText(FindRepositoryFile(
            Path.Combine("src", "Youthnic.LookupApi", "Program.cs")));

        Assert.Contains("app.MapGet(\"/privacy-policy\"", program);
        Assert.Contains("app.MapGet(\"/terms-and-conditions\"", program);
        Assert.Contains("app.MapGet(\"/data-deletion\"", program);
    }

    private static string ReadWebFile(string fileName) =>
        File.ReadAllText(FindRepositoryFile(
            Path.Combine("src", "Youthnic.LookupApi", "wwwroot", fileName)));

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }
}