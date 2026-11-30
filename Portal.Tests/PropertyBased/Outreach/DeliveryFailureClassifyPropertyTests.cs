using FsCheck;
using FsCheck.Xunit;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;
using Random = System.Random;

namespace Portal.Tests.PropertyBased.Outreach;

/// <summary>
/// Task 7.2: Delivery_Failure_Rule classification, retry decisions and validation.
/// Validates: Requirements 33.3, 33.4, 33.5, 33.11.
/// </summary>
public class DeliveryFailureClassifyPropertyTests
{
    private const int MaxAttempts = 3;

    private static readonly string[] EnhancedCodes = { "5.1.1", "5.1.2", "5.2.1", "4.2.2", "5.2.2", "5.7.1", "4.4.1" };
    private static readonly int[] ReplyCodes = { 421, 450, 451, 452, 535, 550, 553, 554 };
    private static readonly string[] Patterns = { "user unknown", "does not exist", "mailbox full", "blocked", "try again" };

    /// <summary>The 15 rows seeded by migration 237 (Requirement 33 criterion 11).</summary>
    public static List<DeliveryFailureRule> SeedRules()
    {
        var id = 0;
        DeliveryFailureRule Rule(string name, string? enhanced, int? reply, string? pattern, DeliveryFailureClass cls,
            int retries, int backoff, DeliveryFailureAction action, bool hardBounce, int priority) => new()
        {
            Id = ++id, ReasonName = name, EnhancedStatusCode = enhanced, SmtpReplyCode = reply, ResponseTextPattern = pattern,
            FailureClass = cls, RetryCount = retries, InitialBackoffSeconds = backoff, Action = action,
            IsHardBounce = hardBounce, Priority = priority, IsActive = true
        };

        var pr = DeliveryFailureClass.PermanentRecipient;
        var tmp = DeliveryFailureClass.Temporary;
        return new List<DeliveryFailureRule>
        {
            Rule("Address does not exist", "5.1.1", null, null, pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Address does not exist", null, 550, "user unknown", pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Address does not exist", null, 550, "does not exist", pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Address does not exist", null, 550, "no such user", pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Bad destination domain", "5.1.2", null, null, pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Mailbox disabled", "5.2.1", null, null, pr, 0, 0, DeliveryFailureAction.SuppressAddress, true, 100),
            Rule("Mailbox full", "4.2.2", null, null, tmp, 1, 86400, DeliveryFailureAction.None, false, 100),
            Rule("Mailbox full", "5.2.2", null, null, tmp, 1, 86400, DeliveryFailureAction.None, false, 100),
            Rule("Temporary server problem", null, 421, null, tmp, 3, 900, DeliveryFailureAction.None, false, 50),
            Rule("Temporary server problem", null, 450, null, tmp, 3, 900, DeliveryFailureAction.None, false, 50),
            Rule("Temporary server problem", null, 451, null, tmp, 3, 900, DeliveryFailureAction.None, false, 50),
            Rule("Temporary server problem", null, 452, null, tmp, 3, 900, DeliveryFailureAction.None, false, 50),
            Rule("Blocked or policy refusal", "5.7.1", null, null, DeliveryFailureClass.PermanentPolicy, 0, 0, DeliveryFailureAction.PauseSender, false, 100),
            Rule("Blocked or policy refusal", null, 554, null, DeliveryFailureClass.PermanentPolicy, 0, 0, DeliveryFailureAction.PauseSender, false, 50),
            Rule("Authentication failed", null, 535, null, DeliveryFailureClass.Authentication, 0, 0, DeliveryFailureAction.PauseSender, false, 100)
        };
    }

    /// <summary>A random valid rule set: permanent classes never carry retries (the database constraint).</summary>
    private static List<DeliveryFailureRule> RandomRules(Random random)
    {
        var rules = new List<DeliveryFailureRule>();
        var count = random.Next(0, 12);
        for (var i = 0; i < count; i++)
        {
            var cls = (DeliveryFailureClass)random.Next(1, 5);
            var permanent = cls is DeliveryFailureClass.PermanentRecipient or DeliveryFailureClass.PermanentPolicy;
            string? enhanced = random.Next(2) == 0 ? EnhancedCodes[random.Next(EnhancedCodes.Length)] : null;
            int? reply = random.Next(2) == 0 ? ReplyCodes[random.Next(ReplyCodes.Length)] : null;
            string? pattern = random.Next(3) == 0 ? Patterns[random.Next(Patterns.Length)] : null;
            if (enhanced == null && reply == null && pattern == null)
                reply = ReplyCodes[random.Next(ReplyCodes.Length)];

            rules.Add(new DeliveryFailureRule
            {
                Id = i + 1, ReasonName = "rule " + i, EnhancedStatusCode = enhanced, SmtpReplyCode = reply,
                ResponseTextPattern = pattern, FailureClass = cls, RetryCount = permanent ? 0 : random.Next(0, 4),
                InitialBackoffSeconds = random.Next(0, 3600), Action = (DeliveryFailureAction)random.Next(0, 3),
                Priority = random.Next(0, 5), IsActive = random.Next(5) != 0
            });
        }
        return rules;
    }

    private static (int Reply, string Text) RandomReply(Random random)
    {
        var reply = ReplyCodes[random.Next(ReplyCodes.Length)];
        var parts = new List<string> { reply.ToString() };
        if (random.Next(2) == 0)
            parts.Add(EnhancedCodes[random.Next(EnhancedCodes.Length)]);
        if (random.Next(2) == 0)
            parts.Add(Patterns[random.Next(Patterns.Length)]);
        parts.Add("server text");
        return (reply, string.Join(' ', parts));
    }

    [Property(MaxTest = 500)]
    public bool PermanentMatch_NeverRetries(int seed, PositiveInt attempts)
    {
        var random = new Random(seed);
        var rules = RandomRules(random);
        var (reply, text) = RandomReply(random);
        var classification = DeliveryFailureService.Classify(rules, reply, text);
        var decision = DeliveryFailureService.DecideRetry(classification, attempts.Get, MaxAttempts);

        return !classification.IsPermanent || !decision.IsRetry;
    }

    [Property(MaxTest = 500)]
    public bool NoMatch_IsUnclassified_WithoutRetry(int seed, PositiveInt attempts)
    {
        var random = new Random(seed);
        var rules = RandomRules(random);
        var classification = DeliveryFailureService.Classify(rules, 599, "599 9.9.9 nothing known");

        // 599 and 9.9.9 appear in no generated rule; only a text pattern could match, and none of
        // the patterns appear in this text.
        var decision = DeliveryFailureService.DecideRetry(classification, attempts.Get, MaxAttempts);
        return classification.IsUnclassified && classification.Rule == null && !decision.IsRetry;
    }

    [Property(MaxTest = 500)]
    public bool Retries_NeverExceedRuleCountOrPlatformMaximum(int seed)
    {
        var random = new Random(seed);
        var rules = RandomRules(random);
        var (reply, text) = RandomReply(random);
        var classification = DeliveryFailureService.Classify(rules, reply, text);
        if (classification.Rule == null)
            return true;

        var maxAttempts = random.Next(1, 6);
        var attempts = 1;
        while (DeliveryFailureService.DecideRetry(classification, attempts, maxAttempts).IsRetry)
        {
            attempts++;
            if (attempts > 20)
                return false;
        }

        var retries = attempts - 1;
        return retries <= classification.Rule.RetryCount && attempts <= maxAttempts;
    }

    [Property(MaxTest = 500)]
    public bool LevelPrecedence_AndPriority_AreRespected(int seed)
    {
        var random = new Random(seed);
        var rules = RandomRules(random);
        var (reply, text) = RandomReply(random);
        var classification = DeliveryFailureService.Classify(rules, reply, text);
        var enhanced = DeliveryFailureService.ParseEnhancedStatusCode(text);

        bool Matches(DeliveryFailureRule rule) =>
            rule.IsActive
            && (rule.EnhancedStatusCode == null || rule.EnhancedStatusCode == enhanced)
            && (rule.SmtpReplyCode == null || rule.SmtpReplyCode == reply)
            && (rule.ResponseTextPattern == null || text.Contains(rule.ResponseTextPattern, StringComparison.OrdinalIgnoreCase));

        RuleMatchLevel Level(DeliveryFailureRule rule) =>
            rule.EnhancedStatusCode != null ? RuleMatchLevel.EnhancedStatusCode
            : rule.SmtpReplyCode != null ? RuleMatchLevel.SmtpReplyCode
            : RuleMatchLevel.ResponseText;

        var matching = rules.Where(Matches).ToList();
        if (matching.Count == 0)
            return classification.IsUnclassified;

        var bestLevel = matching.Min(Level);
        var expected = matching.Where(rule => Level(rule) == bestLevel)
            .OrderByDescending(rule => rule.Priority).ThenBy(rule => rule.Id).First();

        return classification.Rule?.Id == expected.Id && classification.MatchLevel == bestLevel;
    }

    // ------------------------------------------------------------------ seed rules

    [Fact]
    public void Seed_550_511_IsAddressDoesNotExist_SuppressAndHardBounce()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 550, "550 5.1.1 <info@x.example>: Recipient address rejected: User unknown");

        Assert.Equal("Address does not exist", result.Rule!.ReasonName);
        Assert.Equal(RuleMatchLevel.EnhancedStatusCode, result.MatchLevel);
        Assert.Equal(DeliveryFailureAction.SuppressAddress, result.Action);
        Assert.True(result.IsHardBounce);
        Assert.False(DeliveryFailureService.DecideRetry(result, 1, MaxAttempts).IsRetry);
    }

    [Fact]
    public void Seed_550_WithoutEnhancedCode_MatchesOnText()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 550, "550 Mailbox does not exist here");

        Assert.Equal("Address does not exist", result.Rule!.ReasonName);
        Assert.Equal(RuleMatchLevel.SmtpReplyCode, result.MatchLevel);
    }

    [Fact]
    public void Seed_Bare550_IsUnclassified_FailSafe()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 550, "550 Requested action not taken");

        Assert.True(result.IsUnclassified);
        Assert.False(DeliveryFailureService.DecideRetry(result, 1, MaxAttempts).IsRetry);
    }

    [Fact]
    public void Seed_452_422_IsMailboxFull_OneRetryAfter24Hours()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 452, "452 4.2.2 Mailbox full");

        Assert.Equal("Mailbox full", result.Rule!.ReasonName);
        var first = DeliveryFailureService.DecideRetry(result, 1, MaxAttempts);
        Assert.True(first.IsRetry);
        Assert.Equal(TimeSpan.FromHours(24), first.Delay);
        Assert.False(DeliveryFailureService.DecideRetry(result, 2, MaxAttempts).IsRetry);
    }

    [Fact]
    public void Seed_421_IsTemporary_BackoffDoubles_UntilPlatformMaximum()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 421, "421 Service not available, try again later");

        Assert.Equal("Temporary server problem", result.Rule!.ReasonName);
        Assert.Equal(TimeSpan.FromMinutes(15), DeliveryFailureService.DecideRetry(result, 1, MaxAttempts).Delay);
        Assert.Equal(TimeSpan.FromMinutes(30), DeliveryFailureService.DecideRetry(result, 2, MaxAttempts).Delay);
        // The rule allows 3 retries but the platform maximum is 3 attempts in total.
        Assert.False(DeliveryFailureService.DecideRetry(result, 3, MaxAttempts).IsRetry);
    }

    [Fact]
    public void Seed_535_IsAuthentication_PauseSender()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 535, "535 Authentication credentials invalid");

        Assert.Equal("Authentication failed", result.Rule!.ReasonName);
        Assert.Equal(DeliveryFailureAction.PauseSender, result.Action);
        Assert.False(DeliveryFailureService.DecideRetry(result, 1, MaxAttempts).IsRetry);
    }

    [Fact]
    public void Seed_554_571_IsPolicy_PauseSender_EnhancedCodeWins()
    {
        var result = DeliveryFailureService.Classify(SeedRules(), 554, "554 5.7.1 Message rejected due to policy");

        Assert.Equal("Blocked or policy refusal", result.Rule!.ReasonName);
        Assert.Equal(RuleMatchLevel.EnhancedStatusCode, result.MatchLevel);
        Assert.Equal(DeliveryFailureAction.PauseSender, result.Action);
        Assert.True(result.IsPermanent);
    }

    [Fact]
    public void InactiveRules_AreIgnored()
    {
        var rules = SeedRules();
        rules.ForEach(rule => rule.IsActive = false);

        Assert.True(DeliveryFailureService.Classify(rules, 550, "550 5.1.1 user unknown").IsUnclassified);
    }

    [Theory]
    [InlineData("550 5.1.1 user unknown", "5.1.1")]
    [InlineData("452 4.2.2 Mailbox full", "4.2.2")]
    [InlineData("421 Service not available", null)]
    [InlineData("Version 10.5.1.1 of the server", null)]
    public void EnhancedCode_IsParsed(string text, string? expected)
    {
        Assert.Equal(expected, DeliveryFailureService.ParseEnhancedStatusCode(text));
    }

    // ------------------------------------------------------------------ validation

    private static DeliveryFailureRule ValidRule() => new()
    {
        ReasonName = "Example", SmtpReplyCode = 451, FailureClass = DeliveryFailureClass.Temporary,
        RetryCount = 2, InitialBackoffSeconds = 60, Action = DeliveryFailureAction.None, IsActive = true
    };

    [Fact]
    public void Validation_AcceptsAValidRule_AndEverySeedRule()
    {
        Assert.Empty(DeliveryFailureService.Validate(ValidRule(), MaxAttempts));
        Assert.All(SeedRules(), rule => Assert.Empty(DeliveryFailureService.Validate(rule, MaxAttempts)));
    }

    [Theory]
    [InlineData(DeliveryFailureClass.PermanentRecipient)]
    [InlineData(DeliveryFailureClass.PermanentPolicy)]
    public void Validation_RejectsRetryOnPermanentClass(DeliveryFailureClass cls)
    {
        var rule = ValidRule();
        rule.FailureClass = cls;
        rule.RetryCount = 1;

        Assert.Contains(DeliveryFailureService.Validate(rule, MaxAttempts), error => error.Contains("Permanent"));
    }

    [Fact]
    public void Validation_RejectsRetryAbovePlatformMaximum()
    {
        var rule = ValidRule();
        rule.RetryCount = MaxAttempts + 1;

        Assert.Contains(DeliveryFailureService.Validate(rule, MaxAttempts), error => error.Contains("platform maximum"));
    }

    [Fact]
    public void Validation_RejectsRuleWithoutCriterion_AndBadEnhancedCode()
    {
        var empty = ValidRule();
        empty.SmtpReplyCode = null;
        Assert.NotEmpty(DeliveryFailureService.Validate(empty, MaxAttempts));

        var bad = ValidRule();
        bad.EnhancedStatusCode = "5.1";
        Assert.Contains(DeliveryFailureService.Validate(bad, MaxAttempts), error => error.Contains("5.1.1"));
    }
}
