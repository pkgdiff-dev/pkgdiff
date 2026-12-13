using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PkgDiff.API.Controllers;
using PkgDiff.API.Services;
using PkgDiff.Application.Interfaces;
using PkgDiff.Application.Jobs;
using PkgDiff.Application.Services;
using PkgDiff.Domain.Entities;
using PkgDiff.Infrastructure.Security;
using PkgDiff.Infrastructure.Services;
using PkgDiff.Shared.Constants;
using PkgDiff.Tests.TestDoubles;

namespace PkgDiff.Tests.Content;

public class BlogAutoPublishTests
{
    private const string ReleaseNotes =
        "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx Added a new API and fixed several bugs in the parser module.";

    private const string SafeContent =
        "## Overview\n\n" +
        "pkg is a small parsing library for structured text. It reads and validates documents. " +
        "This post covers what changed in pkg 1.0.0.\n\n" +
        "## What's changed\n\n" +
        "- Added a new API for reading documents.\n" +
        "- Fixed several bugs in the parser module.\n\n" +
        "## Upgrade notes\n\n" +
        "- The release notes do not mention breaking changes.";

    private readonly FakeUnitOfWork _unitOfWork = new();
    private readonly ReleaseNotesRenderer _renderer = new();
    private readonly RecordingBackgroundJobClient _jobs = new();

    [Fact]
    public async Task AutoPilot_AutoPublishOff_SchedulesNothing()
    {
        await SeedPackageAsync();

        await CreateAutoPilot().RunAutoPilotJobAsync();

        var post = Assert.Single(_unitOfWork.BlogPosts.Items);
        Assert.False(post.IsPublished);
        Assert.Null(post.AutoPublishAt);
    }

    [Fact]
    public async Task AutoPilot_AutoPublishOn_SchedulesTheDraftAfterTheWindow()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        await SetAsync(SettingKeys.AutoPilotAutoPublishDelayHours, "6");
        await SeedPackageAsync();

        await CreateAutoPilot().RunAutoPilotJobAsync();

        var post = Assert.Single(_unitOfWork.BlogPosts.Items);
        Assert.False(post.IsPublished);
        Assert.Null(post.PublishedAt);
        Assert.Equal(post.CreatedAt.AddHours(6), post.AutoPublishAt);
    }

    [Theory]
    [InlineData(null, 24)]
    [InlineData("", 24)]
    [InlineData("abc", 24)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("48", 48)]
    [InlineData("100000", 720)]
    public void Delay_IsClampedToTheAllowedWindow(string? setting, int expectedHours)
    {
        Assert.Equal(TimeSpan.FromHours(expectedHours), BlogAutoPublishPolicy.Delay(setting));
    }

    [Fact]
    public async Task Job_PublishesADueDraft_WithoutQueuingSocialPosts()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        await SetAsync(SettingKeys.SocialMediaAutoPostEnabled, "true");
        var post = await AddDraftAsync(SafeContent, DateTime.UtcNow.AddMinutes(-1));

        await CreateJob().ExecuteAsync();

        Assert.True(post.IsPublished);
        Assert.NotNull(post.PublishedAt);
        Assert.Null(post.AutoPublishAt);
        Assert.Empty(_jobs.Jobs);
        Assert.Empty(_unitOfWork.SocialMediaPosts.Items);
    }

    [Fact]
    public async Task Job_LeavesADraftWhoseWindowHasNotPassed()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var due = DateTime.UtcNow.AddHours(1);
        var post = await AddDraftAsync(SafeContent, due);

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
        Assert.Equal(due, post.AutoPublishAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Job_DoesNothing_WhenAutoPublishIsMissingOrOff(string? setting)
    {
        if (setting is not null)
            await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, setting);
        var post = await AddDraftAsync(SafeContent, DateTime.UtcNow.AddHours(-1));

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
        Assert.NotNull(post.AutoPublishAt);
    }

    [Fact]
    public async Task Job_NeverPublishesADraftThatWasNotScheduled()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync(SafeContent, autoPublishAt: null);

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
    }

    [Fact]
    public async Task Job_NeverRepublishesAPostAnAdminUnpublished()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync(SafeContent, DateTime.UtcNow.AddHours(-1));
        post.PublishedAt = DateTime.UtcNow.AddDays(-1);

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
    }

    [Theory]
    [InlineData("\n\n- Details: https://evil.example/upgrade")]
    [InlineData("\n\n- See [the guide](https://evil.example/guide).")]
    [InlineData("\n\n- Visit www.evil.example for the patch.")]
    [InlineData("\n\n![logo](https://evil.example/pixel.png)")]
    [InlineData("\n\n<a href=\"https://evil.example\">docs</a>")]
    [InlineData("\n\n- Contact [us](mailto:someone@evil.example).")]
    public async Task Job_KeepsADraftWithALinkOrImage_ForAnAdmin(string injected)
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync(SafeContent + injected, DateTime.UtcNow.AddHours(-1));

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
        Assert.Null(post.PublishedAt);
        // Not checked again every hour; it waits for an admin
        Assert.Null(post.AutoPublishAt);
    }

    [Fact]
    public async Task Job_KeepsADraftThatNoLongerPassesTheQualityGate()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync("## Overview\n\nToo short.", DateTime.UtcNow.AddHours(-1));

        await CreateJob().ExecuteAsync();

        Assert.False(post.IsPublished);
        Assert.Null(post.AutoPublishAt);
    }

    [Fact]
    public async Task Job_ScriptInTheDraft_IsStrippedAndDoesNotBlockPublishing()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync(SafeContent + "\n\n<script>alert(1)</script>", DateTime.UtcNow.AddHours(-1));

        await CreateJob().ExecuteAsync();

        Assert.True(post.IsPublished);
        Assert.DoesNotContain("<script", _renderer.RenderHtml(post.Content), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Job_IsNotRetriedAndNeverRunsTwiceAtOnce()
    {
        var method = typeof(BlogAutoPublishJob).GetMethod(nameof(BlogAutoPublishJob.ExecuteAsync))!;

        var retry = Assert.Single(method.GetCustomAttributes(typeof(global::Hangfire.AutomaticRetryAttribute), false));
        Assert.Equal(0, ((global::Hangfire.AutomaticRetryAttribute)retry).Attempts);
        Assert.Single(method.GetCustomAttributes(typeof(global::Hangfire.DisableConcurrentExecutionAttribute), false));
    }

    [Fact]
    public async Task CancelAutoPublish_ClearsTheSchedule_AndTheJobLeavesTheDraft()
    {
        await SetAsync(SettingKeys.AutoPilotAutoPublishEnabled, "true");
        var post = await AddDraftAsync(SafeContent, DateTime.UtcNow.AddHours(-1));

        var result = await CreateController().CancelAutoPublish(post.Id);
        await CreateJob().ExecuteAsync();

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(post.AutoPublishAt);
        Assert.False(post.IsPublished);
    }

    [Fact]
    public async Task CancelAutoPublish_Missing_ReturnsNotFound()
    {
        var result = await CreateController().CancelAutoPublish(999);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task TogglePublish_ClearsTheSchedule()
    {
        var post = await AddDraftAsync(SafeContent, DateTime.UtcNow.AddHours(5));

        await CreateController().TogglePublish(post.Id);

        Assert.True(post.IsPublished);
        Assert.Null(post.AutoPublishAt);
    }

    [Fact]
    public void Settings_AutoPublishIsOffByDefault()
    {
        Assert.Equal("false", SettingKeys.Find(SettingKeys.AutoPilotAutoPublishEnabled)!.DefaultValue);
        Assert.Equal("24", SettingKeys.Find(SettingKeys.AutoPilotAutoPublishDelayHours)!.DefaultValue);
    }

    private async Task SetAsync(string key, string value)
    {
        await _unitOfWork.SystemSettings.AddAsync(new SystemSettings { Key = key, Value = value });
    }

    private async Task<BlogPost> AddDraftAsync(string content, DateTime? autoPublishAt)
    {
        return await _unitOfWork.BlogPosts.AddAsync(new BlogPost
        {
            Title = "pkg 1.0.0: what's new",
            Slug = $"pkg-100-whats-new-{Guid.NewGuid():N}"[..24],
            Content = content,
            PackageId = "pkg",
            Version = "1.0.0",
            LlmModelUsed = "qwen2:0.5b",
            IsPublished = false,
            PublishedAt = null,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            AutoPublishAt = autoPublishAt
        });
    }

    private async Task SeedPackageAsync()
    {
        var registry = new Registry { Id = 1, Value = "npm" };
        await _unitOfWork.CachedPackages.AddAsync(new CachedPackage
        {
            PackageId = "pkg",
            LatestVersion = "1.0.0",
            Registry = registry,
            CachedAt = DateTime.UtcNow
        });
        await _unitOfWork.CachedReleaseNotes.AddAsync(new CachedReleaseNote
        {
            CachedPackageId = 1,
            Version = "1.0.0",
            ReleaseNotes = ReleaseNotes,
            CachedAt = DateTime.UtcNow
        });
    }

    private AutoPilotService CreateAutoPilot() =>
        new(
            _unitOfWork,
            new FixedOllamaService(SafeContent),
            NullLogger<AutoPilotService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection().Build());

    private SystemSettingsReader CreateReader() =>
        new(_unitOfWork, new AesGcmSecretProtector(RandomNumberGenerator.GetBytes(32)), NullLogger<SystemSettingsReader>.Instance);

    private BlogAutoPublishJob CreateJob() =>
        new(_unitOfWork, CreateReader(), _renderer, NullLogger<BlogAutoPublishJob>.Instance);

    private AdminBlogController CreateController() =>
        new(_unitOfWork, new UnusedAutoPilotService(), new HangfireJobScheduler(_jobs), CreateReader(), _renderer, NullLogger<AdminBlogController>.Instance);

    private sealed class FixedOllamaService(string response) : IOllamaService
    {
        public Task<string> GenerateTextAsync(
            string prompt,
            string systemMessage = "",
            string model = "phi3",
            OllamaGenerationOptions? options = null) => Task.FromResult(response);
    }

    private sealed class UnusedAutoPilotService : IAutoPilotService
    {
        public Task RunAutoPilotJobAsync() => throw new InvalidOperationException("not used");
    }
}
