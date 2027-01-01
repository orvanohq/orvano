using System.Globalization;
using System.Text;

namespace Orvano.Modules.Database.Types;

/// <summary>
/// The naming rules of spec 0036 (AC-3): singular PascalCase type names, lowerCamelCase Dart members, the reserved
/// lists and the claiming that keeps every name unique. The same rules serve both languages.
/// </summary>
internal static class TypeNames
{
    /// <summary>The singular of one word (AC-3's rule list, first match wins).</summary>
    public static string Singular(string word)
    {
        if (word.Length > 3 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("xes", StringComparison.Ordinal)
            || word.EndsWith("ches", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal)
            || word.EndsWith("zzes", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        if (word.EndsWith("uses", StringComparison.Ordinal))
        {
            return word.Length > 4 && !IsVowel(word[^5]) ? word[..^2] : word[..^1];
        }

        if (word.EndsWith("ss", StringComparison.Ordinal) || word.EndsWith("us", StringComparison.Ordinal)
            || word.EndsWith("is", StringComparison.Ordinal))
        {
            return word;
        }

        return word.Length > 1 && word[^1] == 's' ? word[..^1] : word;
    }

    /// <summary>The PascalCase of a snake case name, its last word made singular when <paramref name="singular"/>.</summary>
    public static string Pascal(string name, bool singular)
    {
        var words = Words(name);
        var text = new StringBuilder(name.Length);
        for (var i = 0; i < words.Count; i++)
        {
            var word = singular && i == words.Count - 1 ? Singular(words[i]) : words[i];
            text.Append(Capitalize(word));
        }

        return text.ToString();
    }

    /// <summary>The lowerCamelCase of a snake case name (<c>created_at</c> gives <c>createdAt</c>).</summary>
    public static string Camel(string name)
    {
        var words = Words(name);
        var text = new StringBuilder(name.Length);
        for (var i = 0; i < words.Count; i++)
        {
            text.Append(i == 0 ? words[i] : Capitalize(words[i]));
        }

        return text.ToString();
    }

    /// <summary>
    /// The Dart constant name of an enum value before claiming (AC-6): the lowerCamelCase of its ASCII letter and digit
    /// runs, <c>empty</c> when there are none, prefixed with <c>v</c> when it starts with a digit.
    /// </summary>
    public static string EnumMember(string value)
    {
        var runs = new List<string>();
        var run = new StringBuilder();
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                run.Append(c);
            }
            else if (run.Length > 0)
            {
                runs.Add(run.ToString());
                run.Clear();
            }
        }

        if (run.Length > 0)
        {
            runs.Add(run.ToString());
        }

        if (runs.Count == 0)
        {
            return "empty";
        }

        var text = new StringBuilder();
        for (var i = 0; i < runs.Count; i++)
        {
            var word = runs[i];
            text.Append(i == 0 ? char.ToLowerInvariant(word[0]) + word[1..] : Capitalize(word));
        }

        var name = text.ToString();
        return char.IsAsciiDigit(name[0]) ? "v" + name : name;
    }

    /// <summary>The words of a snake case name, empty ones skipped.</summary>
    private static List<string> Words(string name) => [.. name.Split('_', StringSplitOptions.RemoveEmptyEntries)];

    private static string Capitalize(string word) =>
        word.Length == 0 ? word : char.ToUpperInvariant(word[0]).ToString(CultureInfo.InvariantCulture) + word[1..];

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    /// <summary>The file's own top level names.</summary>
    public static readonly string[] FileNames = ["Json", "OrvanoFileLink", "Database", "Tables"];

    /// <summary>
    /// Every capitalized name the SDK packages declare (<c>orvano</c> on npm, <c>orvano</c> and <c>orvano_flutter</c> on
    /// pub, <c>Orvano.Sdk</c> on NuGet). <c>TypeNamesSdkTests</c> fails when the packages declare one that is missing here.
    /// </summary>
    public static readonly string[] SdkNames =
    [
        "CreateDatabaseRequest", "CreateDatabaseType", "DatabaseClient", "DatabaseDeleteParams", "DatabaseDryRun", "DatabaseId", "DatabaseInfo",
        "DatabaseListParams", "DatabaseServerDryRun", "DatabaseServerService", "DatabaseService",
        "AccountId", "AdminClient", "AdminClientBaseOptions", "AdminClientOptions", "AgentTokenId", "AgentTokenIssuer",
        "AgentTokenListAuditEventsParams", "AgentTokenProject", "AgentTokenServerDryRun", "AgentTokenServerService", "AnyColumn", "AnyDatabase",
        "ApiCall", "ApiErrorInit", "ApiKey", "ApiKeyId", "ApiKeyServerService", "AppleSheet", "Attempt", "AuditActor", "AuditActorType", "AuditDiff",
        "AuditEvent", "AuditEventId", "AuditTarget", "AuthDryRun", "AuthEvent", "AuthLinkAction", "AuthLinkResult", "AuthService", "AuthSession",
        "AuthState", "AuthStateBuilder", "BrowserClient", "BrowserClientConfig", "BrowserClientHandle", "BrowserSession", "BrowserSessionEvent",
        "BrowserSessionState", "BrowserTab", "CallOptions", "CallSignal", "ChangePasswordRequest", "ClientIpOption", "ClientOptions",
        "ClientServices", "ColumnKind", "CompareColumn", "ContractService", "CookieReader", "CookieWriter", "CreateUserRequest",
        "CreateUserSessionRequest", "Credential", "CredentialHeaders", "Credentials", "CurrentAgentToken", "CurrentUserSession", "DbClient",
        "DbQuery", "DbRow", "DbRowBulkInsert", "DbRowBulkResult", "DbRowCount", "DbTransactionOp", "DbTransactionRequest", "DbTransactionResult",
        "DbTransactionStep", "DbTransactionStepResult", "DirectSender", "DryRunEffects", "DryRunEvent", "DryRunFile",
        "DryRunResult", "EmailLinkInput", "EmailLinkResult", "EqColumn", "ErrorCatalogDocument", "ErrorCatalogEntry", "ErrorCode",
        "EventCatalogDocument", "EventCatalogEntry", "FieldProblem", "FilterValue", "Forwarding", "GenericDatabase", "GenericTable", "HeaderSource",
        "HttpTransport", "IdTokenSignInRequest", "Jwks", "KeptVerifier", "KeyCredentials", "LinkResults", "MagicLinkSignInRequest",
        "MemorySessionStorage", "NextConfig", "NextOptions", "OAuthSignInRequest", "OAuthStart", "OAuthStartResult", "OAuthVerifiers", "OrderOptions",
        "OrganizationId", "Orvano", "OrvanoAbortedException", "OrvanoApiError", "OrvanoApiException", "OrvanoClient", "OrvanoClientProvider",
        "OrvanoClientProviderProps", "OrvanoColumn", "OrvanoCompareColumn", "OrvanoContext", "OrvanoDb", "OrvanoEqColumn", "OrvanoError",
        "OrvanoErrorCode", "OrvanoErrorCodes", "OrvanoException", "OrvanoFieldError", "OrvanoFilter", "OrvanoFlutter", "OrvanoGoogleOptions",
        "OrvanoNetworkError", "OrvanoNetworkException", "OrvanoProvider", "OrvanoProviderProps", "OrvanoRelation", "OrvanoResponseException",
        "OrvanoRowHiddenError", "OrvanoRowHiddenException", "OrvanoServer", "OrvanoSession", "OrvanoSessionStorageException", "OrvanoSignInException",
        "OrvanoTable", "OrvanoTextColumn", "Page", "PasscodeSignInRequest", "PasswordRecoveryRequest", "PasswordResetRequest",
        "PasswordSignInRequest", "PasswordSignUpRequest", "PluginSeams", "ProjectId", "ProjectScope", "ProxyOptions", "PublicJwk", "QueryParams",
        "QueryTable", "RefreshInput", "RefreshOutcome", "RefreshSessionRequest", "RequestId", "RequestScope", "RouteHandlers", "RowCountParams",
        "RowCreateManyParams", "RowCreateParams", "RowDryRun", "RowGetParams", "RowInsert", "RowJson", "RowListParams", "RowQuery", "RowService",
        "RowTable", "RowUpdate", "RowUpdateParams", "Seams", "SearchParamsLike", "SecretValue", "SecureSessionStorage", "SelectCheck", "SelectResult",
        "SendEmailVerificationRequest", "SendMagicLinkRequest", "SendPasscodeRequest", "ServerClient", "ServerServices", "ServerSession",
        "ServerSessionState", "SessionCookieOptions", "SessionEvent", "SessionManager", "SessionManagerOptions", "SessionState", "SessionStorage",
        "SessionStore", "SignOutReason", "SortColumn", "StartOAuthOptions", "StartOAuthRequest", "TableOf", "TableQuery", "TextColumn", "TokenAnswer",
        "TokenPair", "TransactionServerDryRun", "TransactionServerService", "Transport", "TransportOptions", "UpdateUserRequest", "User", "UserId", "UserIdentity", "UserIdentityId", "UserListParams",
        "UserListSessionsParams", "UserServerDryRun", "UserServerService", "UserSession", "UserSessionId", "UserTokens", "ValueOf",
        "VerifyEmailRequest", "WriteOptions",

        // Spec 0020: who a call belongs to, and what ends it.
        "CallOwner", "CallSignals", "OrvanoUserChangedException",

        // Spec 0041: the storage services and the upload seam.
        "BucketId", "FileDryRun", "FileId", "FileListParams", "FileMetadata", "FileService", "FormValue", "OrvanoForm", "OrvanoUpload",
        "ReplaceFileForm", "StoredFile", "UpdateFileRequest", "UploadFileForm",

        // Spec 0051: a file column's link object.
        "OrvanoFileLink",

        // Spec 0043: signed links.
        "FileSignUrlParams", "SignedFileUrl",

        // Spec 0049: image transforms on downloads and links, and the hand written link transform.
        "FileDownloadFit", "FileDownloadFormat", "FileDownloadParams", "FileSignUrlFit", "FileSignUrlFormat", "ImageTransform", "OrvanoImageFit",
        "OrvanoImageFormat", "OrvanoImageTransform",

        // Spec 0045: resumable uploads and the hand written upload options.
        "OrvanoResumable", "OrvanoUploadFile", "ResumableDeps", "ResumableFileService", "ResumableManagementServices", "ResumableMode",
        "ResumableOptions", "ResumableSender", "ResumableSetup", "ResumableUpload", "TusAnswer", "TusRequest", "TusSender", "UploadForm",
        "UploadId", "UploadOptions", "UploadProgress", "UploadRoutes", "UploadService", "UploadState", "WithResumableUpload",

        // Spec 0062: direct function calls.
        "FunctionBodyEncoding", "FunctionCallRequest", "FunctionCallResult", "FunctionDryRun", "FunctionHeaders", "FunctionService", "RunId",

        // Spec 0048: realtime in the SDKs, the React hooks and the internal protocol and channel types.
        "AnyCore", "BroadcastChannel", "BroadcastCore", "BroadcastFrame", "BroadcastHandle", "BroadcastMessage", "ChannelCore",
        "ChannelFilter", "ChannelHost", "ChannelKind", "ChannelStatus", "DataCore", "DataHandle", "ErrorFrame", "EventFrame",
        "FixedRealtimeAuth", "OrvanoRealtime", "OrvanoRealtimeError", "OrvanoRealtimeException", "PongFrame", "PresenceChange",
        "PresenceChannel", "PresenceCore", "PresenceEvent", "PresenceFrame", "PresenceHandle", "PresenceMember", "RawCaller", "RawMember",
        "ReadyFrame", "RealtimeAuth", "RealtimeAuthChange", "RealtimeAuthKind", "RealtimeCaller", "RealtimeChannel", "RealtimeConnection",
        "RealtimeErrorInit", "RealtimeEvent", "RealtimeLimits", "RealtimeMessage", "RealtimeOptions", "RealtimeResync", "RealtimeSeams",
        "RealtimeStatus", "RealtimeTimings", "ResumedFrame", "ServerFrame", "SocketConnector", "SubscribedFrame", "TimerFactory",
        "UnsubscribedFrame", "UseBroadcastOptions", "UsePresenceOptions", "UseRealtimeOptions", "WebSocketConstructor", "WebSocketEventLike",
        "WebSocketLike",

        // Spec 0054: email sends, topics and the user's subscriptions.
        "AddSubscriberRequest", "CreateTopicRequest", "EmailListSendsParams", "EmailSend", "EmailSendId", "EmailSendRecipients",
        "EmailServerDryRun", "EmailServerService", "EmailSubscription", "EmailSubscriptionDryRun", "EmailSubscriptionListParams",
        "EmailSubscriptionService", "EmailTopic", "EmailTopicId", "EmailUnsubscribeConfirmParams", "EmailUnsubscribeDryRun",
        "EmailUnsubscribeGetParams", "EmailUnsubscribeService", "SendEmailRequest", "SubscribeRequest", "TopicListParams",
        "TopicListSubscribersParams", "TopicServerDryRun", "TopicServerService", "TopicSubscriber", "UnsubscribeLink", "UpdateTopicRequest",

        // Spec 0056: email templates, scheduled sends and one send's messages.
        "CreateTemplateRequest", "EmailId", "EmailListMessagesParams", "EmailSendMessage", "EmailTemplate", "EmailTemplateId",
        "EmailTemplateSummary", "EmailVariables", "TemplateListParams", "TemplateServerDryRun", "TemplateServerService",
        "UpdateTemplateRequest",
        // Spec 0063: the OAuth client an agent token was issued to.
        "AgentTokenOAuthClient", "OAuthClientId",

        // Spec 0073: the C# package's own names (its seam and the services the other packages call ...ServerService).
        "AgentTokenDryRun", "AgentTokenService", "ApiKeyService", "EmailDryRun", "EmailService", "IOrvanoEnumValue", "IOrvanoPresence",
        "IOrvanoValue", "OrvanoEnumConverter", "OrvanoServerOptions", "TemplateDryRun", "TemplateService", "TopicDryRun", "TopicService",
        "TransactionDryRun", "TransactionService", "UserDryRun", "UserService",
    ];

    /// <summary>TypeScript's global types and values, and Dart's core, async, convert and math types.</summary>
    public static readonly string[] BuiltInNames =
    [
        // TypeScript and JavaScript.
        "AbortController", "AbortSignal", "Array", "ArrayBuffer", "ArrayLike", "AsyncGenerator", "AsyncIterable", "AsyncIterableIterator",
        "AsyncIterator", "Atomics", "Audio", "Awaited", "BigInt", "BigInt64Array", "BigUint64Array", "Blob", "Boolean", "Capitalize", "Comment",
        "ConstructorParameters", "Console", "Crypto", "DataView", "Date", "Document", "DOMException", "Element", "Error", "EvalError", "Event",
        "EventTarget", "Exclude", "Extract", "File", "FileList", "Float32Array", "Float64Array", "FormData", "Function", "Generator", "Headers",
        "History", "HTMLElement", "Image", "Infinity", "InstanceType", "Int16Array", "Int32Array", "Int8Array", "Intl", "Iterable",
        "IterableIterator", "Iterator", "JSON", "Location", "Lowercase", "Map", "Math", "NaN", "Navigator", "Node", "NonNullable", "Notification",
        "Number", "Object", "Omit", "OmitThisParameter", "Option", "Parameters", "Partial", "Performance", "Pick", "Promise", "PromiseLike",
        "PropertyKey", "Proxy", "RangeError", "Range", "ReadableStream", "Readonly", "ReadonlyArray", "ReadonlyMap", "ReadonlySet", "Record",
        "ReferenceError", "Reflect", "RegExp", "Request", "Required", "Response", "ReturnType", "Selection", "Set", "SharedArrayBuffer", "Storage",
        "String", "Symbol", "SyntaxError", "Text", "TextDecoder", "TextEncoder", "ThisParameterType", "ThisType", "TypeError", "Uint16Array",
        "Uint32Array", "Uint8Array", "Uint8ClampedArray", "Uncapitalize", "Uppercase", "URIError", "URL", "URLSearchParams", "WeakMap",
        "WeakRef", "WeakSet", "WebSocket", "Window", "Worker", "WritableStream",

        // Dart.
        "ArgumentError", "AssertionError", "Base64Codec", "BigInt", "Codec", "Comparable", "Completer", "ConcurrentModificationError", "Converter",
        "DateTime", "Deprecated", "Duration", "Encoding", "Enum", "Exception", "Expando", "Finalizer", "FormatException", "FutureOr", "Future",
        "IndexError", "Invocation", "JsonCodec", "MapEntry", "Match", "Never", "NoSuchMethodError", "Null", "OutOfMemoryError", "Pattern", "Point",
        "Random", "Rectangle", "RuneIterator", "Runes", "Sink", "StackOverflowError", "StackTrace", "StateError", "Stopwatch", "Stream",
        "StreamController", "StreamSubscription", "StringBuffer", "StringSink", "Timer", "Type", "TypeError", "UnimplementedError",
        "UnsupportedError", "Uri", "UriData", "Utf8Codec", "WeakReference", "Zone", "List",
    ];

    /// <summary>The widgets, material and painting names a Flutter file usually has in scope.</summary>
    public static readonly string[] FlutterNames =
    [
        "Action", "Actions", "Align", "Alignment", "Animation", "AnimationController", "AppBar", "AspectRatio", "Autocomplete", "Axis", "Badge",
        "Banner", "Border", "BorderRadius", "BorderSide", "BottomSheet", "BoxConstraints", "BoxDecoration", "BoxShadow", "Brightness", "BuildContext",
        "Builder", "Button", "Canvas", "Card", "Center", "Checkbox", "Chip", "CircleAvatar", "Clip", "Color", "ColorScheme", "Colors", "Column",
        "Constraints", "Container", "Curve", "Curves", "Decoration", "Dialog", "Directionality", "Dismissible", "Divider", "Draggable", "Drawer",
        "DropdownButton", "EdgeInsets", "ElevatedButton", "Expanded", "Feedback", "Flex", "Flexible", "Flow", "Focus", "FocusNode", "Form",
        "FormField", "Gesture", "GestureDetector", "Gradient", "GridView", "Hero", "Icon", "IconButton", "IconData", "Icons", "ImageProvider",
        "Ink", "InkWell", "Intent", "Key", "Layout", "LayoutBuilder", "ListTile", "ListView", "Listener", "Locale", "Material", "MaterialApp",
        "Matrix4", "Menu", "MediaQuery", "Navigator", "Offset", "Opacity", "Orientation", "Overlay", "Padding", "Paint", "Path", "Picture",
        "Placeholder", "Positioned", "Radio", "Radius", "Rect", "RenderBox", "RenderObject", "Route", "Row", "SafeArea", "Scaffold", "Scrollbar",
        "Semantics", "Shadow", "Shape", "ShapeBorder", "Shortcuts", "Size", "SizedBox", "Slider", "Sliver", "SnackBar", "Spacer", "Stack", "State",
        "StatefulWidget", "StatelessWidget", "Step", "Stepper", "Switch", "Tab", "TabBar", "Table", "TableRow", "TextButton", "TextField",
        "TextSpan", "TextStyle", "Theme", "ThemeData", "Ticker", "Title", "Tooltip", "Transform", "Tween", "Typography", "Velocity", "Viewport",
        "Visibility", "Widget", "Wrap",
    ];

    /// <summary>Every name a generated type may not take (AC-3).</summary>
    public static readonly IReadOnlySet<string> ReservedTypes =
        new HashSet<string>([.. FileNames, .. SdkNames, .. BuiltInNames, .. FlutterNames], StringComparer.Ordinal);

    /// <summary>Dart's reserved words and built in identifiers, and the members of <c>Object</c>.</summary>
    public static readonly string[] DartReservedMembers =
    [
        "abstract", "as", "assert", "async", "await", "base", "break", "case", "catch", "class", "const", "continue", "covariant", "default",
        "deferred", "do", "dynamic", "else", "enum", "export", "extends", "extension", "external", "factory", "false", "final", "finally", "for",
        "Function", "get", "hide", "if", "implements", "import", "in", "interface", "is", "late", "library", "mixin", "new", "null", "of", "on",
        "operator", "part", "required", "rethrow", "return", "sealed", "set", "show", "static", "super", "switch", "sync", "this", "throw", "true",
        "try", "type", "typedef", "var", "void", "when", "while", "with", "yield",
        "hashCode", "runtimeType", "toString", "noSuchMethod",
        "bool", "double", "int", "num",
    ];

    /// <summary>The <c>Tables</c> class's reserved members.</summary>
    public static readonly IReadOnlySet<string> TablesMembers = Members();

    /// <summary>A row class's reserved members.</summary>
    public static readonly IReadOnlySet<string> RowMembers = Members("fromJson", "toJson");

    /// <summary>An insert or update class's reserved members.</summary>
    public static readonly IReadOnlySet<string> WriteMembers = Members("toJson", "clear");

    /// <summary>A table class's reserved members: its own and every member of the SDK's <c>OrvanoTable</c>.</summary>
    public static readonly IReadOnlySet<string> TableMembers = Members("name", "decode");

    /// <summary>An enum extension type's reserved members.</summary>
    public static readonly IReadOnlySet<string> EnumMembers = Members("value", "values");

    private static HashSet<string> Members(params string[] own) => new([.. DartReservedMembers, .. own], StringComparer.Ordinal);

    /// <summary>Claims one Dart member name in a class: a reserved name gets <c>$</c>, a repeat the next free number.</summary>
    public static string ClaimMember(string name, IReadOnlySet<string> reserved, ISet<string> taken)
    {
        var candidate = reserved.Contains(name) ? name + "$" : name;
        candidate = NextFree(candidate, n => taken.Contains(n));
        taken.Add(candidate);
        return candidate;
    }

    /// <summary>Claims one type name across the file: a reserved or taken name gets the next free number.</summary>
    public static string ClaimType(string name, ISet<string> taken)
    {
        var candidate = NextFree(name, n => taken.Contains(n) || ReservedTypes.Contains(n));
        taken.Add(candidate);
        return candidate;
    }

    /// <summary><paramref name="name"/> if free, else the first of <c>name2</c>, <c>name3</c>, … that is.</summary>
    public static string NextFree(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name))
        {
            return name;
        }

        for (var n = 2; ; n++)
        {
            var numbered = name + n.ToString(CultureInfo.InvariantCulture);
            if (!isTaken(numbered))
            {
                return numbered;
            }
        }
    }
}
