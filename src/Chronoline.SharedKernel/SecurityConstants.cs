namespace Chronoline.SharedKernel;

public static class ApiScopes
{
    public const string EventsWrite = "events:write";
    public const string TimelineRead = "timeline:read";
    public const string Admin = "admin";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        EventsWrite,
        TimelineRead,
        Admin
    };
}

public static class SecurityPolicies
{
    public const string EventsWrite = "EventsWrite";
    public const string TimelineRead = "TimelineRead";
    public const string Admin = "Admin";
    public const string AdminUi = "AdminUi";
}

public static class AuthSchemes
{
    public const string ApiKey = "ApiKey";
}
