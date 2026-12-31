using MiniErp.Web;
using Shouldly;

namespace MiniErp.UnitTests.Web;

/// <summary>When the session of the UI ends by itself (ADR-0033).</summary>
public class SessionTests
{
    private static readonly DateTimeOffset Login = new(2026, 12, 31, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("00:29:59", false)]
    [InlineData("00:30:00", true)]
    public void A_session_ends_after_30_minutes_without_a_request(string pause, bool ended)
    {
        var session = NewSession();
        var lastRequest = Login.AddHours(2);
        session.WasUsedAt(lastRequest);

        session.HasEndedAt(lastRequest + TimeSpan.Parse(pause)).ShouldBe(ended);
    }

    [Theory]
    [InlineData("09:59:59", false)]
    [InlineData("10:00:00", true)]
    public void A_session_ends_10_hours_after_the_login_however_much_it_is_used(string length, bool ended)
    {
        var session = NewSession();
        var now = Login + TimeSpan.Parse(length);
        session.WasUsedAt(now);

        session.HasEndedAt(now).ShouldBe(ended);
    }

    private static Session NewSession() => new("key", new SessionTokens("access", "refresh", Login.AddMinutes(5)), Login);
}
