using Hangfire;
using Microsoft.Extensions.Logging;
using PkgDiff.Application.Interfaces;
using PkgDiff.Application.Services;
using PkgDiff.Domain.Interfaces;
using PkgDiff.Shared.Constants;

namespace PkgDiff.Application.Jobs;

public class BlogAutoPublishJob
{
    public const string RecurringJobId = "blog-auto-publish";

    private const int BatchSize = 20;

    private readonly IUnitOfWork _unitOfWork;
    private readonly ISystemSettingsReader _settingsReader;
    private readonly IReleaseNotesRenderer _renderer;
    private readonly ILogger<BlogAutoPublishJob> _logger;

    public BlogAutoPublishJob(
        IUnitOfWork unitOfWork,
        ISystemSettingsReader settingsReader,
        IReleaseNotesRenderer renderer,
        ILogger<BlogAutoPublishJob> logger)
    {
        _unitOfWork = unitOfWork;
        _settingsReader = settingsReader;
        _renderer = renderer;
        _logger = logger;
    }

    // Hourly; a failed run is simply picked up by the next one
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync()
    {
        // Turning the setting off stops every scheduled post; a missing setting means off
        if (!BlogAutoPublishPolicy.IsEnabled(await _settingsReader.GetAsync(SettingKeys.AutoPilotAutoPublishEnabled)))
            return;

        var now = DateTime.UtcNow;
        var due = await _unitOfWork.ToListAsync(_unitOfWork.BlogPosts.Query()
            .Where(b => !b.IsPublished && b.PublishedAt == null && b.AutoPublishAt != null && b.AutoPublishAt <= now)
            .OrderBy(b => b.AutoPublishAt)
            .Take(BatchSize));

        foreach (var post in due)
        {
            if (!BlogAutoPublishPolicy.IsDue(post, now))
                continue;

            if (BlogAutoPublishPolicy.CanPublish(post, _renderer.RenderHtml(post.Content), out var reason))
            {
                post.IsPublished = true;
                post.PublishedAt = now;
                _logger.LogInformation("Auto-published AutoPilot blog post {BlogPostId}", post.Id);
            }
            else
            {
                // Left as a draft for an admin; clearing the time stops it being checked every hour
                _logger.LogWarning("AutoPilot blog post {BlogPostId} was not auto-published: {Reason}", post.Id, reason);
            }

            // Social posting is deliberately not queued: it only follows an explicit admin publish
            post.AutoPublishAt = null;
            await _unitOfWork.BlogPosts.UpdateAsync(post);
            await _unitOfWork.SaveChangesAsync();
        }
    }
}
