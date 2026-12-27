using Wc.App;
using Wc.Core.Clean;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class DuplicateAndLeftoverSelectionTests
{
    private const string Packages = @"C:\Users\u\AppData\Local\Packages";
    private const string Child = @"C:\Users\u\AppData\Local\Packages\Contoso.App_abc";

    private static DuplicateGroup Group(params string[] paths) =>
        new(1000, "abc123", paths);

    [Fact]
    public void Planner_EmptyOrNullGroups_ReturnsEmpty()
    {
        Assert.Empty(DuplicateSelectionPlanner.Build(null, DuplicateKeepStrategy.ShortestPath));
        Assert.Empty(DuplicateSelectionPlanner.Build([], DuplicateKeepStrategy.PreferredDirectory, @"C:\nonexistent"));
    }

    [Theory]
    [InlineData(DuplicateKeepStrategy.ShortestPath)]
    [InlineData(DuplicateKeepStrategy.NewestModified)]
    [InlineData(DuplicateKeepStrategy.FirstEnumerated)]
    public void Planner_AllStrategies_KeepInCandidates_ExtrasDisjoint_NothingPreselected(DuplicateKeepStrategy strategy)
    {
        var paths = Enumerable.Range(0, 10).Select(i => $@"C:\folder\sub{i:D2}\file_{i}.dat").ToArray();
        var choice = Assert.Single(DuplicateSelectionPlanner.Build([Group(paths)], strategy));
        Assert.Contains(choice.KeepPath, choice.Candidates);
        Assert.False(choice.SelectedByDefault);
        Assert.False(choice.PreferredDirectoryFallback);
        var extras = choice.Extras;
        Assert.DoesNotContain(choice.KeepPath, extras);
        Assert.Equal(choice.Candidates.Count - 1, extras.Count);
        Assert.Equal(paths.Length, extras.Count + 1);
        Assert.Equal(9 * 1000L, extras.Count * 1000L);
    }

    [Fact]
    public void Planner_TwoFileGroups_ShortestAndFirstAndNewest()
    {
        var g = Group(@"C:\b\longer-name\file.bin", @"C:\a\file.bin");
        var shortest = Assert.Single(DuplicateSelectionPlanner.Build([g], DuplicateKeepStrategy.ShortestPath));
        Assert.Equal(@"C:\a\file.bin", shortest.KeepPath);
        Assert.Equal([@"C:\b\longer-name\file.bin"], shortest.Extras);

        var first = Assert.Single(DuplicateSelectionPlanner.Build([g], DuplicateKeepStrategy.FirstEnumerated));
        Assert.Equal(g.Paths[0], first.KeepPath);

        // Groups of 10 files: extras = 9 in every strategy
        var ten = Enumerable.Range(1, 10).Select(i => $@"C:\d{i:D2}\f.bin").ToArray();
        var c10 = Assert.Single(DuplicateSelectionPlanner.Build([Group(ten)], DuplicateKeepStrategy.ShortestPath));
        Assert.Equal(9, c10.Extras.Count);
    }

    [Fact]
    public void Planner_NewestModified_PicksNewestFile_AndSurvivesMissingPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s3-dup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var older = Path.Combine(dir, "older-longer.dat");
            var newer = Path.Combine(dir, "new.dat");
            File.WriteAllText(older, "same content bytes");
            File.WriteAllText(newer, "same content bytes");
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(older, now.AddHours(-5));
            File.SetLastWriteTimeUtc(newer, now.AddHours(-1));

            var missing = Path.Combine(dir, "missing.dat");
            var group = Group(missing, older, newer);
            var choice = Assert.Single(DuplicateSelectionPlanner.Build([group], DuplicateKeepStrategy.NewestModified));
            Assert.Equal(newer, choice.KeepPath);
            Assert.Contains(missing, choice.Extras);
            Assert.DoesNotContain(newer, choice.Extras);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Planner_PreferredDirectory_MatchesPrefixAndFallsBackWithFlag()
    {
        var pref = Path.Combine(Path.GetTempPath(), "wc-s3-pref-" + Guid.NewGuid().ToString("N"));
        var preferredSub = Path.Combine(pref, "keep");
        var otherDir = Path.Combine(pref, "other");
        Directory.CreateDirectory(preferredSub);
        Directory.CreateDirectory(otherDir);
        try
        {
            var inPref = Path.Combine(preferredSub, "a.bin");
            var inOther = Path.Combine(otherDir, "b.bin");
            var shortOther = Path.Combine(otherDir, "z");
            var groups = new[]
            {
                Group(inOther, inPref),
                Group(inOther, shortOther), // none inside preferredSub
            };
            var choices = DuplicateSelectionPlanner.Build(groups, DuplicateKeepStrategy.PreferredDirectory, preferredSub);
            Assert.Equal(2, choices.Count);
            Assert.Equal(inPref, choices[0].KeepPath);
            Assert.False(choices[0].PreferredDirectoryFallback);
            Assert.DoesNotContain(inPref, choices[0].Extras);

            Assert.Equal(shortOther, choices[1].KeepPath); // fallback ShortestPath
            Assert.True(choices[1].PreferredDirectoryFallback);

            // Invalid preferredDirectory (relative or with .. or nonexistent) also falls back.
            foreach (var bad in new[] { "relative\\dir", pref + @"\..\nope", Path.Combine(pref, "does-not-exist") })
            {
                var fallback = Assert.Single(DuplicateSelectionPlanner.Build([groups[0]], DuplicateKeepStrategy.PreferredDirectory, bad));
                Assert.True(fallback.PreferredDirectoryFallback);
                Assert.Contains(fallback.KeepPath, fallback.Candidates);
            }
        }
        finally
        {
            try { Directory.Delete(pref, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IsDirectChildOfPackages_AcceptsExactChild_RejectsDepthParentOtherRootAndDots()
    {
        Assert.True(LeftoverService.IsDirectChildOfPackages(Child, Packages, out var okReason), okReason);
        Assert.Equal("", okReason);
        Assert.True(LeftoverService.IsDirectChildOfPackages(Child + @"\", Packages + @"\", out _));
        // Case-insensitive parent comparison
        Assert.True(LeftoverService.IsDirectChildOfPackages(Child.ToUpperInvariant(), Packages.ToLowerInvariant(), out _));

        Assert.False(LeftoverService.IsDirectChildOfPackages(Child + @"\AC\LocalState", Packages, out _)); // depth 2
        Assert.False(LeftoverService.IsDirectChildOfPackages(Child + @"\file.dll", Packages, out _)); // nested file
        Assert.False(LeftoverService.IsDirectChildOfPackages(Packages, Packages, out _)); // Packages root itself
        Assert.False(LeftoverService.IsDirectChildOfPackages(@"C:\Users\u\AppData\Local", Packages, out _)); // parent folder
        Assert.False(LeftoverService.IsDirectChildOfPackages(Child + @"\..", Packages, out _)); // raw ..
        Assert.False(LeftoverService.IsDirectChildOfPackages(Packages + @"\..\Other\Contoso.App_abc", Packages, out _));
        Assert.False(LeftoverService.IsDirectChildOfPackages(Child.Replace("C:", "D:"), Packages, out _)); // different drive
        Assert.False(LeftoverService.IsDirectChildOfPackages(Child, @"C:\Users\someone-else\AppData\Local\Packages", out _)); // foreign ancestor
        Assert.False(LeftoverService.IsDirectChildOfPackages(@"\\server\share\Packages\App_x", @"\\server\share\Packages", out _)); // UNC
        Assert.False(LeftoverService.IsDirectChildOfPackages(@"C:\Users\u\AppData\Local\Packages\Bad..Name", Packages, out _));
        Assert.False(LeftoverService.IsDirectChildOfPackages(@"C:\Users\u\AppData\Local\Packages\..", Packages, out _));
        Assert.False(LeftoverService.IsDirectChildOfPackages("relative", Packages, out _));
    }

    [Fact]
    public void TryVerifyStillOrphaned_DelegateSeams_CoverReparseFileMissingAndReinstall()
    {
        // Reparse point on the folder
        Assert.False(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => true, p => p.Contains("Contoso", StringComparison.Ordinal), [], out var r1));
        Assert.Contains("reparse", r1, StringComparison.OrdinalIgnoreCase);

        // Reparse point on Packages itself
        Assert.False(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => true, p => p.EndsWith("Packages", StringComparison.Ordinal), [], out var r2));
        Assert.Contains("reparse", r2, StringComparison.OrdinalIgnoreCase);

        // File rather than directory
        Assert.False(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => false, _ => false, [], out var r3));

        // Reinstalled package (fresh PackageManager list contains FamilyName)
        Assert.False(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => true, _ => false, ["contoso.app_abc"], out var r4)); // case-insensitive
        Assert.Contains("зарегистрирован", r4);

        // PackageManager read failed (null family list) -> fail closed
        Assert.False(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => true, _ => false, null, out var r5));

        // Valid orphan passes
        Assert.True(LeftoverService.TryVerifyStillOrphaned(Child, Packages,
            _ => true, _ => false, ["Other.App_xyz"], out var r6));
        Assert.Equal("", r6);
    }

    [Fact]
    public void FilterStillOrphaned_ExcludesReinstalledPackagesAndKeepsOnlyVerified()
    {
        var child2 = @"C:\Users\u\AppData\Local\Packages\Fresh.App_zzz";
        var (verified, rejected) = LeftoverService.FilterStillOrphaned(
            [Child, child2, Child + @"\sub"], Packages, _ => true, _ => false, ["Fresh.App_zzz"]);
        Assert.Equal([Child], verified);
        Assert.Equal(2, rejected.Count);
    }

    [Fact]
    public void BuildLeftoverRules_UniqueIdsMinAgeZeroAndPolicy_NonBrokerDirectEnginePath()
    {
        var p2 = @"C:\Users\u\AppData\Local\Packages\Other.App_def";
        var rules = LeftoverService.BuildLeftoverRules([Child, p2, Child], Packages);
        Assert.Equal(2, rules.Count); // duplicate path deduplicated
        Assert.Equal(2, rules.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(rules, r =>
        {
            Assert.StartsWith("user.leftover.appx.", r.Id, StringComparison.Ordinal);
            Assert.False(r.DefaultSelected);
            Assert.False(r.RequiresAdmin);
            Assert.Equal(0, Assert.Single(r.Paths).MinAgeDays);
            Assert.True(DeletionPathPolicy.IsAllowed(Assert.Single(r.Paths).Path, out _));
        });
        Assert.Equal("user.leftover.appx.0", rules[0].Id);
        Assert.Equal("user.leftover.appx.1", rules[1].Id);

        // Documented reason for direct non-broker CleanEngine: SanitizeRules only accepts user.clean.*
        // ids with ${variable} templates and MinAgeDays >= 1, so it rejects literal leftover rules.
        var sanitized = UserCleanerImportService.SanitizeRules(rules, out var rejected);
        Assert.Empty(sanitized);
        Assert.NotEmpty(rejected);

        // Exclusions in PathSelectionModel default to DeletionPathPolicy.IsAllowed.
        var model = new PathSelectionModel(
        [
            new PathChecklistItem(Child, "A", 10, 1, "orphan"),
            new PathChecklistItem(@"C:\", "Root", 100, 1, "danger"),
            new PathChecklistItem(@"\\srv\share\pkg", "Unc", 50, 1, "network"),
        ]);
        Assert.Equal(3, model.Count);
        Assert.Equal(0, model.SelectedCount);
        Assert.True(model.IsEligible(0));
        Assert.False(model.IsEligible(1));
        Assert.False(model.IsEligible(2));
        Assert.True(model.SelectAll() == 1);
        Assert.Equal([Child], model.SelectedPaths);
        Assert.All(model.SelectedPaths, p => Assert.True(DeletionPathPolicy.IsAllowed(p, out _)));
        model.ClearAll();
        Assert.Empty(model.SelectedPaths);
        Assert.False(model.Toggle(-1));
        Assert.False(model.Toggle(3));
        Assert.False(SetSelectedAndReturn(model, -1, true));
        model.SetSelected(0, true);
        Assert.Single(model.SelectedPaths);
    }

    [Fact]
    public void PathSelectionModel_ToggleAndIndices_OnlyValidEligibleIndicesChangeState()
    {
        var items = Enumerable.Range(0, 3)
            .Select(i => new PathChecklistItem($@"C:\data\p{i}", "item" + i, i * 100, i, "r"))
            .ToArray();
        var m = new PathSelectionModel(items, p => p.Contains("p1") || p.Contains("p0", StringComparison.OrdinalIgnoreCase));
        Assert.True(m.Toggle(0));
        Assert.False(m.Toggle(2)); // ineligible
        Assert.Equal(1, m.SelectedCount);
        Assert.Equal(0L, new PathSelectionModel([]).SelectedBytes);
        m.SetSelected(1, true);
        Assert.Equal(2, m.SelectedCount);
        Assert.Equal(100L + 0L, m.SelectedBytes); // item0 bytes=0, item1 bytes=100
        Assert.Equal(2, m.SelectAll()); // SelectAll skips ineligible index 2
    }

    private static bool SetSelectedAndReturn(PathSelectionModel model, int index, bool value)
    {
        model.SetSelected(index, value);
        return model.IsSelected(index);
    }

    [Fact]
    public void CleanEngine_Analyze_DirectLeftoverRuleWithMinAgeZero_FindsFreshFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s3-eng-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "fresh.bin");
            File.WriteAllBytes(file, new byte[512]);
            var rules = LeftoverService.BuildLeftoverRules([], Packages);
            Assert.Empty(rules);

            // Use a rule with the same shape (unique user.leftover.appx.0, MinAgeDays = 0) on a temp dir.
            var rule = new CleanRule
            {
                Id = "user.leftover.appx.0",
                Category = "cleaning",
                Group = Loc.Tr("Остатки Store-приложений"),
                Title = "test",
                Risk = "low",
                DefaultSelected = false,
                RequiresAdmin = false,
                Paths = [new CleanPath { Path = dir, MinAgeDays = 0 }],
            };
            var engine = new CleanEngine { IsPendingReboot = () => false };
            var scan = engine.Analyze([rule], exclusions: []);
            Assert.False(scan.Cancelled);
            Assert.Single(scan.Items);
            Assert.Empty(scan.RejectedPaths);
            Assert.Equal(512L, scan.TotalBytes);
            Assert.Equal("user.leftover.appx.0", scan.Items[0].RuleId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DuplicateCleaner_UnsafeRootPath_IsRejectedBeforeAnyRecycleCall()
    {
        var result = DuplicateCleaner.Recycle([@"C:\", @"\\server\share\file.txt"], IntPtr.Zero);
        Assert.Equal(2, result.Count);
        Assert.All(result, r => Assert.Equal(DeleteOutcome.Unsafe, r.Outcome));
        Assert.Equal(0L, result.Sum(r => r.Bytes));
    }

    [Fact]
    public void DuplicateReviewDialog_DefaultNothingSelected_StrategyNeverChecksGroups()
    {
        RunSta(() =>
        {
            var groups = new[]
            {
                new DuplicateGroup(100, "h1", [@"C:\long\sub\one.dat", @"C:\two.dat", @"C:\mid\three.dat"]),
                new DuplicateGroup(50, "h2", [@"C:\g1\a.dat", @"C:\g2\b.dat"]),
            };
            using var dlg = new DuplicateReviewDialog(groups);
            Assert.Equal(2, dlg.GroupCount);
            Assert.False(dlg.IsGroupChecked(0));
            Assert.False(dlg.IsGroupChecked(1));
            Assert.Empty(dlg.SelectedPathsToRecycle);
            Assert.False(dlg.ConfirmEnabled);

            dlg.SetGroupCheckedForTest(0, true);
            Assert.True(dlg.IsGroupChecked(0));
            Assert.False(dlg.IsGroupChecked(1));
            Assert.Equal(2, dlg.SelectedPathsToRecycle.Count);
            Assert.DoesNotContain(dlg.KeepPathForGroup(0), dlg.SelectedPathsToRecycle);
            Assert.True(dlg.ConfirmEnabled);

            // Manual keep switch via model seam
            dlg.SetKeepPathForTest(0, groups[0].Paths[0]);
            Assert.Equal(groups[0].Paths[0], dlg.KeepPathForGroup(0));
            Assert.DoesNotContain(groups[0].Paths[0], dlg.SelectedPathsToRecycle);

            // Strategy rule only changes KeepPath, never checkboxes.
            dlg.ApplyStrategyForTest(DuplicateKeepStrategy.PreferredDirectory, @"C:\nonexistent_pref_dir_xyz", allGroups: true);
            Assert.True(dlg.IsGroupChecked(0));
            Assert.False(dlg.IsGroupChecked(1));
            Assert.Equal(2, dlg.FallbackGroupCount);
            Assert.DoesNotContain(dlg.KeepPathForGroup(0), dlg.SelectedPathsToRecycle);
            Assert.Contains("1 из 2", dlg.SummaryText);
        });
    }

    [Fact]
    public void PathChecklistDialog_DefaultUnchecked_PolicyRejectedCannotBeChecked()
    {
        RunSta(() =>
        {
            var items = new[]
            {
                new PathChecklistItem(Child, "Contoso", 1024, 3, "orphan"),
                new PathChecklistItem(@"C:\", "Root", 9999, 99, "root"),
                new PathChecklistItem(@"C:\Users\u\AppData\Local\Packages\B.App_1", "B", 2048, 4, "orphan"),
            };
            using var dlg = new PathChecklistDialog("Test", "desc", items);
            Assert.Equal(3, dlg.ItemCount);
            Assert.Empty(dlg.SelectedPaths);
            Assert.False(dlg.ConfirmEnabled);

            dlg.ToggleRowForTest(0);
            Assert.Equal([Child], dlg.SelectedPaths);
            Assert.True(dlg.ConfirmEnabled);

            dlg.ToggleRowForTest(1); // rejected by DeletionPathPolicy
            Assert.Single(dlg.SelectedPaths);

            dlg.ToggleRowForTest(99); // invalid index ignored
            Assert.Single(dlg.SelectedPaths);

            dlg.SetRowCheckedForTest(0, false);
            Assert.Empty(dlg.SelectedPaths);
            Assert.False(dlg.ConfirmEnabled);
        });
    }

    [Fact]
    public void NewS3Strings_HaveEnglishTranslations()
    {
        Assert.Equal("Duplicate groups", Loc.TranslateFor(UiLanguage.English, "Группы дубликатов"));
        Assert.Equal("Select all eligible…", Loc.TranslateFor(UiLanguage.English, "Выбрать все подходящие…"));
        Assert.Empty(EnStrings.Duplicates);
    }

    private static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA test thread timed out");
        if (captured is not null) throw new Xunit.Sdk.XunitException("STA test failed: " + captured);
    }
}
