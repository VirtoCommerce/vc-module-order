using System;
using System.IO;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public class ModuleTests
{
    [Fact]
    public void CleanUpStaleScopedTempDirectories_RemovesOnlyDirectoriesOlderThanTheStaleThreshold()
    {
        // Arrange: an isolated root (never the real system temp folder) - this runs concurrently with other
        // tests that create and rely on their own real "vc-invoice-pdf-*" directories directly under the
        // system temp folder, and this method deletes what it finds.
        var isolatedRoot = Directory.CreateTempSubdirectory("vc-invoice-pdf-cleanup-test-");
        try
        {
            var staleDirectory = Directory.CreateDirectory(Path.Combine(isolatedRoot.FullName, "vc-invoice-pdf-stale"));
            var freshDirectory = Directory.CreateDirectory(Path.Combine(isolatedRoot.FullName, "vc-invoice-pdf-fresh"));
            Directory.SetLastWriteTimeUtc(staleDirectory.FullName, DateTime.UtcNow - TimeSpan.FromMinutes(10));

            // Act
            Module.CleanUpStaleScopedTempDirectories(new LogSpy(), isolatedRoot.FullName, TimeSpan.FromMinutes(5));

            // Assert
            Directory.Exists(staleDirectory.FullName).Should().BeFalse(
                "a directory old enough that no legitimately-still-running conversion could own it must be removed");
            Directory.Exists(freshDirectory.FullName).Should().BeTrue(
                "a directory younger than the staleness threshold may still belong to a conversion genuinely in " +
                "flight on this or another process sharing the same temp folder, and must not be removed");
        }
        finally
        {
            Directory.Delete(isolatedRoot.FullName, recursive: true);
        }
    }
}
