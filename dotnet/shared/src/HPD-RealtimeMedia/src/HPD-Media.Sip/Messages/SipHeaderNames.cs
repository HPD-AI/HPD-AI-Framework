#nullable enable

using System.Collections.Frozen;

namespace HPD.Media.Sip;

/// <summary>
/// Header field names the stack knows, in their full form (RFC 3261 section 20 and extensions). Matching is ASCII
/// case-insensitive and accepts the compact forms (<see cref="GetFullName"/>).
/// </summary>
public static class SipHeaderNames
{
#pragma warning disable CS1591 // The constant names are the header names.
    public const string Accept = "Accept";
    public const string AcceptContact = "Accept-Contact";
    public const string AcceptEncoding = "Accept-Encoding";
    public const string AcceptLanguage = "Accept-Language";
    public const string AlertInfo = "Alert-Info";
    public const string Allow = "Allow";
    public const string AllowEvents = "Allow-Events";
    public const string AuthenticationInfo = "Authentication-Info";
    public const string Authorization = "Authorization";
    public const string CallId = "Call-ID";
    public const string CallInfo = "Call-Info";
    public const string Contact = "Contact";
    public const string ContentDisposition = "Content-Disposition";
    public const string ContentEncoding = "Content-Encoding";
    public const string ContentLanguage = "Content-Language";
    public const string ContentLength = "Content-Length";
    public const string ContentType = "Content-Type";
    public const string CSeq = "CSeq";
    public const string Date = "Date";
    public const string Diversion = "Diversion";
    public const string ErrorInfo = "Error-Info";
    public const string Event = "Event";
    public const string Expires = "Expires";
    public const string FlowTimer = "Flow-Timer";
    public const string From = "From";
    public const string HistoryInfo = "History-Info";
    public const string Identity = "Identity";
    public const string IdentityInfo = "Identity-Info";
    public const string InReplyTo = "In-Reply-To";
    public const string MaxForwards = "Max-Forwards";
    public const string MimeVersion = "MIME-Version";
    public const string MinExpires = "Min-Expires";
    public const string MinSE = "Min-SE";
    public const string Organization = "Organization";
    public const string PAssertedIdentity = "P-Asserted-Identity";
    public const string Path = "Path";
    public const string PPreferredIdentity = "P-Preferred-Identity";
    public const string Priority = "Priority";
    public const string Privacy = "Privacy";
    public const string ProxyAuthenticate = "Proxy-Authenticate";
    public const string ProxyAuthorization = "Proxy-Authorization";
    public const string ProxyRequire = "Proxy-Require";
    public const string RAck = "RAck";
    public const string Reason = "Reason";
    public const string RecordRoute = "Record-Route";
    public const string ReferredBy = "Referred-By";
    public const string ReferSub = "Refer-Sub";
    public const string ReferTo = "Refer-To";
    public const string RejectContact = "Reject-Contact";
    public const string RemotePartyId = "Remote-Party-ID";
    public const string Replaces = "Replaces";
    public const string ReplyTo = "Reply-To";
    public const string RequestDisposition = "Request-Disposition";
    public const string Require = "Require";
    public const string RetryAfter = "Retry-After";
    public const string Route = "Route";
    public const string RSeq = "RSeq";
    public const string Server = "Server";
    public const string ServiceRoute = "Service-Route";
    public const string SessionExpires = "Session-Expires";
    public const string Subject = "Subject";
    public const string SubscriptionState = "Subscription-State";
    public const string Supported = "Supported";
    public const string Timestamp = "Timestamp";
    public const string To = "To";
    public const string Unsupported = "Unsupported";
    public const string UserAgent = "User-Agent";
    public const string Via = "Via";
    public const string Warning = "Warning";
    public const string WwwAuthenticate = "WWW-Authenticate";
#pragma warning restore CS1591

    /// <summary>
    /// Returns the full name for <paramref name="name"/>: the canonical spelling of a known header (compact forms
    /// expanded: a b c d e f i j k l m n o r s t u v x y, RFC 3261 section 7.3.3 and the IANA registry), or
    /// <paramref name="name"/> itself for an unknown header.
    /// </summary>
    public static string GetFullName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        SipHeaderId id = SipHeaderTable.Lookup(name);
        return id == SipHeaderId.Unknown ? name : SipHeaderTable.FullName(id);
    }

    /// <summary>Returns the compact form of a header name, or null when it has none.</summary>
    public static char? GetCompactForm(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return SipHeaderTable.CompactForm(SipHeaderTable.Lookup(name));
    }

    /// <summary>Gets whether two header names denote the same header (case-insensitive, compact forms included).</summary>
    public static bool AreEquivalent(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        SipHeaderId x = SipHeaderTable.Lookup(a);
        return x == SipHeaderId.Unknown ? a.Equals(b, StringComparison.OrdinalIgnoreCase) : x == SipHeaderTable.Lookup(b);
    }
}

/// <summary>Identifies a known header for fast matching; <see cref="Unknown"/> for extension headers.</summary>
internal enum SipHeaderId : byte
{
    Unknown = 0,
    Accept, AcceptContact, AcceptEncoding, AcceptLanguage, AlertInfo, Allow, AllowEvents, AuthenticationInfo, Authorization,
    CallId, CallInfo, Contact, ContentDisposition, ContentEncoding, ContentLanguage, ContentLength, ContentType, CSeq, Date,
    Diversion, ErrorInfo, Event, Expires, FlowTimer, From, HistoryInfo, Identity, IdentityInfo, InReplyTo, MaxForwards,
    MimeVersion, MinExpires, MinSE, Organization, PAssertedIdentity, Path, PPreferredIdentity, Priority, Privacy,
    ProxyAuthenticate, ProxyAuthorization, ProxyRequire, RAck, Reason, RecordRoute, ReferredBy, ReferSub, ReferTo,
    RejectContact, RemotePartyId, Replaces, ReplyTo, RequestDisposition, Require, RetryAfter, Route, RSeq, Server,
    ServiceRoute, SessionExpires, Subject, SubscriptionState, Supported, Timestamp, To, Unsupported, UserAgent, Via, Warning,
    WwwAuthenticate,
    Count
}

/// <summary>Name lookup, compact forms, and list/single classification for <see cref="SipHeaderId"/>.</summary>
internal static class SipHeaderTable
{
    private static readonly string[] FullNames = BuildFullNames();
    private static readonly char[] CompactForms = BuildCompactForms();
    private static readonly SipHeaderId[] CompactLookup = BuildCompactLookup();
    private static readonly bool[] ListHeaders = BuildListHeaders();
    private static readonly FrozenDictionary<string, SipHeaderId> ByName = BuildByName();
    private static readonly FrozenDictionary<string, SipHeaderId>.AlternateLookup<ReadOnlySpan<char>> BySpan =
        ByName.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Resolves a header name (full or compact, any case) without allocating.</summary>
    public static SipHeaderId Lookup(ReadOnlySpan<char> name)
    {
        if (name.Length == 1)
        {
            char c = (char)(name[0] | 0x20);
            return c is >= 'a' and <= 'z' ? CompactLookup[c - 'a'] : SipHeaderId.Unknown;
        }

        return BySpan.TryGetValue(name, out SipHeaderId id) ? id : SipHeaderId.Unknown;
    }

    /// <summary>Gets the canonical full name.</summary>
    public static string FullName(SipHeaderId id) => FullNames[(int)id];

    /// <summary>Gets the compact form, or null.</summary>
    public static char? CompactForm(SipHeaderId id) => CompactForms[(int)id] == '\0' ? null : CompactForms[(int)id];

    /// <summary>
    /// Gets whether the header's values are comma-separated lists that may be split (RFC 3261 section 7.3.1); headers whose
    /// grammar allows commas inside a value (Date, the authentication headers, Subject) are never split.
    /// </summary>
    public static bool IsList(SipHeaderId id) => ListHeaders[(int)id];

    /// <summary>Gets whether more than one instance of the header makes a request invalid (RFC 4475 sections 3.3.8-3.3.9).</summary>
    public static bool IsSingleValueMandatory(SipHeaderId id) =>
        id is SipHeaderId.From or SipHeaderId.To or SipHeaderId.CallId or SipHeaderId.CSeq or SipHeaderId.MaxForwards
            or SipHeaderId.ContentLength or SipHeaderId.ContentType;

    private static string[] BuildFullNames()
    {
        var names = new string[(int)SipHeaderId.Count];
        names[0] = string.Empty;
        void Set(SipHeaderId id, string name) => names[(int)id] = name;
        Set(SipHeaderId.Accept, SipHeaderNames.Accept);
        Set(SipHeaderId.AcceptContact, SipHeaderNames.AcceptContact);
        Set(SipHeaderId.AcceptEncoding, SipHeaderNames.AcceptEncoding);
        Set(SipHeaderId.AcceptLanguage, SipHeaderNames.AcceptLanguage);
        Set(SipHeaderId.AlertInfo, SipHeaderNames.AlertInfo);
        Set(SipHeaderId.Allow, SipHeaderNames.Allow);
        Set(SipHeaderId.AllowEvents, SipHeaderNames.AllowEvents);
        Set(SipHeaderId.AuthenticationInfo, SipHeaderNames.AuthenticationInfo);
        Set(SipHeaderId.Authorization, SipHeaderNames.Authorization);
        Set(SipHeaderId.CallId, SipHeaderNames.CallId);
        Set(SipHeaderId.CallInfo, SipHeaderNames.CallInfo);
        Set(SipHeaderId.Contact, SipHeaderNames.Contact);
        Set(SipHeaderId.ContentDisposition, SipHeaderNames.ContentDisposition);
        Set(SipHeaderId.ContentEncoding, SipHeaderNames.ContentEncoding);
        Set(SipHeaderId.ContentLanguage, SipHeaderNames.ContentLanguage);
        Set(SipHeaderId.ContentLength, SipHeaderNames.ContentLength);
        Set(SipHeaderId.ContentType, SipHeaderNames.ContentType);
        Set(SipHeaderId.CSeq, SipHeaderNames.CSeq);
        Set(SipHeaderId.Date, SipHeaderNames.Date);
        Set(SipHeaderId.Diversion, SipHeaderNames.Diversion);
        Set(SipHeaderId.ErrorInfo, SipHeaderNames.ErrorInfo);
        Set(SipHeaderId.Event, SipHeaderNames.Event);
        Set(SipHeaderId.Expires, SipHeaderNames.Expires);
        Set(SipHeaderId.FlowTimer, SipHeaderNames.FlowTimer);
        Set(SipHeaderId.From, SipHeaderNames.From);
        Set(SipHeaderId.HistoryInfo, SipHeaderNames.HistoryInfo);
        Set(SipHeaderId.Identity, SipHeaderNames.Identity);
        Set(SipHeaderId.IdentityInfo, SipHeaderNames.IdentityInfo);
        Set(SipHeaderId.InReplyTo, SipHeaderNames.InReplyTo);
        Set(SipHeaderId.MaxForwards, SipHeaderNames.MaxForwards);
        Set(SipHeaderId.MimeVersion, SipHeaderNames.MimeVersion);
        Set(SipHeaderId.MinExpires, SipHeaderNames.MinExpires);
        Set(SipHeaderId.MinSE, SipHeaderNames.MinSE);
        Set(SipHeaderId.Organization, SipHeaderNames.Organization);
        Set(SipHeaderId.PAssertedIdentity, SipHeaderNames.PAssertedIdentity);
        Set(SipHeaderId.Path, SipHeaderNames.Path);
        Set(SipHeaderId.PPreferredIdentity, SipHeaderNames.PPreferredIdentity);
        Set(SipHeaderId.Priority, SipHeaderNames.Priority);
        Set(SipHeaderId.Privacy, SipHeaderNames.Privacy);
        Set(SipHeaderId.ProxyAuthenticate, SipHeaderNames.ProxyAuthenticate);
        Set(SipHeaderId.ProxyAuthorization, SipHeaderNames.ProxyAuthorization);
        Set(SipHeaderId.ProxyRequire, SipHeaderNames.ProxyRequire);
        Set(SipHeaderId.RAck, SipHeaderNames.RAck);
        Set(SipHeaderId.Reason, SipHeaderNames.Reason);
        Set(SipHeaderId.RecordRoute, SipHeaderNames.RecordRoute);
        Set(SipHeaderId.ReferredBy, SipHeaderNames.ReferredBy);
        Set(SipHeaderId.ReferSub, SipHeaderNames.ReferSub);
        Set(SipHeaderId.ReferTo, SipHeaderNames.ReferTo);
        Set(SipHeaderId.RejectContact, SipHeaderNames.RejectContact);
        Set(SipHeaderId.RemotePartyId, SipHeaderNames.RemotePartyId);
        Set(SipHeaderId.Replaces, SipHeaderNames.Replaces);
        Set(SipHeaderId.ReplyTo, SipHeaderNames.ReplyTo);
        Set(SipHeaderId.RequestDisposition, SipHeaderNames.RequestDisposition);
        Set(SipHeaderId.Require, SipHeaderNames.Require);
        Set(SipHeaderId.RetryAfter, SipHeaderNames.RetryAfter);
        Set(SipHeaderId.Route, SipHeaderNames.Route);
        Set(SipHeaderId.RSeq, SipHeaderNames.RSeq);
        Set(SipHeaderId.Server, SipHeaderNames.Server);
        Set(SipHeaderId.ServiceRoute, SipHeaderNames.ServiceRoute);
        Set(SipHeaderId.SessionExpires, SipHeaderNames.SessionExpires);
        Set(SipHeaderId.Subject, SipHeaderNames.Subject);
        Set(SipHeaderId.SubscriptionState, SipHeaderNames.SubscriptionState);
        Set(SipHeaderId.Supported, SipHeaderNames.Supported);
        Set(SipHeaderId.Timestamp, SipHeaderNames.Timestamp);
        Set(SipHeaderId.To, SipHeaderNames.To);
        Set(SipHeaderId.Unsupported, SipHeaderNames.Unsupported);
        Set(SipHeaderId.UserAgent, SipHeaderNames.UserAgent);
        Set(SipHeaderId.Via, SipHeaderNames.Via);
        Set(SipHeaderId.Warning, SipHeaderNames.Warning);
        Set(SipHeaderId.WwwAuthenticate, SipHeaderNames.WwwAuthenticate);
        return names;
    }

    private static char[] BuildCompactForms()
    {
        var forms = new char[(int)SipHeaderId.Count];
        forms[(int)SipHeaderId.AcceptContact] = 'a';
        forms[(int)SipHeaderId.ReferredBy] = 'b';
        forms[(int)SipHeaderId.ContentType] = 'c';
        forms[(int)SipHeaderId.RequestDisposition] = 'd';
        forms[(int)SipHeaderId.ContentEncoding] = 'e';
        forms[(int)SipHeaderId.From] = 'f';
        forms[(int)SipHeaderId.CallId] = 'i';
        forms[(int)SipHeaderId.RejectContact] = 'j';
        forms[(int)SipHeaderId.Supported] = 'k';
        forms[(int)SipHeaderId.ContentLength] = 'l';
        forms[(int)SipHeaderId.Contact] = 'm';
        forms[(int)SipHeaderId.IdentityInfo] = 'n';
        forms[(int)SipHeaderId.Event] = 'o';
        forms[(int)SipHeaderId.ReferTo] = 'r';
        forms[(int)SipHeaderId.Subject] = 's';
        forms[(int)SipHeaderId.To] = 't';
        forms[(int)SipHeaderId.AllowEvents] = 'u';
        forms[(int)SipHeaderId.Via] = 'v';
        forms[(int)SipHeaderId.SessionExpires] = 'x';
        forms[(int)SipHeaderId.Identity] = 'y';
        return forms;
    }

    private static SipHeaderId[] BuildCompactLookup()
    {
        var lookup = new SipHeaderId[26];
        for (int i = 1; i < (int)SipHeaderId.Count; i++)
        {
            char c = CompactForms[i];
            if (c != '\0')
            {
                lookup[c - 'a'] = (SipHeaderId)i;
            }
        }

        return lookup;
    }

    private static bool[] BuildListHeaders()
    {
        var list = new bool[(int)SipHeaderId.Count];
        foreach (SipHeaderId id in new[]
                 {
                     SipHeaderId.Via, SipHeaderId.Route, SipHeaderId.RecordRoute, SipHeaderId.Contact, SipHeaderId.Allow,
                     SipHeaderId.Supported, SipHeaderId.Require, SipHeaderId.ProxyRequire, SipHeaderId.Unsupported,
                     SipHeaderId.Accept, SipHeaderId.AcceptEncoding, SipHeaderId.AcceptLanguage, SipHeaderId.AllowEvents,
                     SipHeaderId.Path, SipHeaderId.ServiceRoute, SipHeaderId.PAssertedIdentity, SipHeaderId.PPreferredIdentity,
                     SipHeaderId.Diversion, SipHeaderId.RemotePartyId, SipHeaderId.Warning, SipHeaderId.Reason,
                     SipHeaderId.InReplyTo, SipHeaderId.CallInfo, SipHeaderId.AlertInfo, SipHeaderId.ErrorInfo,
                     SipHeaderId.ContentEncoding, SipHeaderId.ContentLanguage, SipHeaderId.HistoryInfo,
                     SipHeaderId.AcceptContact, SipHeaderId.RejectContact
                 })
        {
            list[(int)id] = true;
        }

        return list;
    }

    private static FrozenDictionary<string, SipHeaderId> BuildByName()
    {
        var map = new Dictionary<string, SipHeaderId>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < (int)SipHeaderId.Count; i++)
        {
            map[FullNames[i]] = (SipHeaderId)i;
        }

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
