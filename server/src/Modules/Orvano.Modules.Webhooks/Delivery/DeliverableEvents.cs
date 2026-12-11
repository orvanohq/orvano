using Orvano.Wire.Events;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// The event types a webhook may receive, in the order <c>webhook_event_type.list</c> answers them (spec 0057,
/// "Deliverable events"). Only events of these types that carry a project ever become messages. Adding a type is a
/// spec change: its payload goes through the review table first.
/// </summary>
internal static class DeliverableEvents
{
    public static IReadOnlyList<EventDefinition> All { get; } =
    [
        RowCreated.Definition,
        RowUpdated.Definition,
        RowDeleted.Definition,
        StoredFileCreated.Definition,
        StoredFileUpdated.Definition,
        StoredFileDeleted.Definition,
        BucketCreated.Definition,
        BucketUpdated.Definition,
        BucketDeleted.Definition,
        UserCreated.Definition,
        UserUpdated.Definition,
        UserDeleted.Definition,
        UserEmailVerified.Definition,
        UserPasswordChanged.Definition,
        UserIdentityLinked.Definition,
        UserIdentityRemoved.Definition,
        UserSessionCreated.Definition,
        UserSessionEnded.Definition,
        MigrationApplied.Definition,
        EmailTopicChanged.Created,
        EmailTopicChanged.Updated,
        EmailTopicChanged.Deleted,
        TopicSubscriptionChanged.Subscribed,
        TopicSubscriptionChanged.OptedOut,
        TopicSubscriptionChanged.Removed,
    ];

    private static readonly HashSet<string> Types = [.. All.Select(d => d.Type)];

    /// <summary>Whether events of <paramref name="type"/> may become messages.</summary>
    public static bool Contains(string type) => Types.Contains(type);
}
