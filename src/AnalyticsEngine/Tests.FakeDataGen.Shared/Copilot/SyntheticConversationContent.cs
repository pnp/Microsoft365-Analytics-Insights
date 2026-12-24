using Common.Entities.ConversationContent;
using DataUtils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Net;
using Tests.FakeDataGen.Demo;

namespace Tests.FakeDataGen.Copilot
{
    internal sealed class SyntheticConversationMessage
    {
        private static readonly string[] Workstreams =
        {
            "Contoso Atlas onboarding", "Contoso Cedar supplier review", "Contoso Juniper training",
            "Contoso Harbour handover", "Contoso Northstar pilot", "Contoso Willow service rollout",
            "Contoso Προϋπολογισμός 2027"
        };

        public ConversationContentOriginal Original { get; private set; }
        public int BodyChars { get; private set; }
        public int BodyWords { get; private set; }
        public int AttachmentCount { get; private set; }
        public ResponseSummaryOutcome Outcome { get; private set; }
        public string Summary { get; private set; }

        public static SyntheticConversationMessage Create(string category, int scenarioId, int ordinal, bool response,
            int targetWords, int references)
        {
            // Turns in the same thread share their workstream and facts, even when the user's goal changes.
            uint facts = DemoRandom.Value(0, scenarioId, 0, 3900);
            string topic = Workstreams[facts % (uint)Workstreams.Length];
            bool empty = response && ordinal % 23 == 0;
            var outcome = empty || category == "other" ? ResponseSummaryOutcome.NothingToSummarise
                : ordinal % 29 == 0 ? ResponseSummaryOutcome.Refused : ResponseSummaryOutcome.Summary;
            string summary = null;
            bool alternate = (DemoRandom.Value(0, scenarioId, ordinal, 3901) & 1) == 0;
            string text = empty ? string.Empty
                : TurnText(category, topic, facts, alternate, response, targetWords, out summary);

            bool card = response && !empty && ordinal % 7 == 2;
            bool html = card || references > 0 || ordinal % (response ? 3 : 5) == 1;
            string type = html ? "html" : "text";
            string body = html && text.Length > 0
                ? "<p>" + WebUtility.HtmlEncode(text).Replace("\n\n", "</p><p>").Replace("\n", "<br>") + "</p>"
                : text;
            var attachments = card || references > 0 ? new JArray() : null;
            if (card)
            {
                attachments.Add(new JObject
                {
                    ["attachmentId"] = "contoso-inline",
                    ["contentType"] = ConversationContentRendering.AdaptiveCardContentType,
                    ["name"] = topic + " reply",
                    ["content"] = new JObject
                    {
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = new JArray(new JObject
                        {
                            ["type"] = "TextBlock",
                            ["id"] = ConversationContentRendering.MessageTextBlockId,
                            ["wrap"] = true,
                            ["text"] = text
                        })
                    }.ToString(Formatting.None)
                });
                body = (ordinal % 2 == 0 ? "" : "<p>Details are in the card below.</p>")
                    + "<attachment id=\"contoso-inline\"></attachment>";
            }
            for (int i = 1; i <= references; i++)
            {
                string id = "contoso-ref-" + i;
                attachments.Add(new JObject { ["attachmentId"] = id, ["contentType"] = "reference" });
                body += $"<attachment id=\"{id}\"></attachment>";
            }
            var plainBody = StringUtils.StripHtmlToPlainText(body);
            return new SyntheticConversationMessage
            {
                Original = ConversationContentRendering.BuildOriginal(type, body, attachments),
                BodyChars = plainBody?.Length ?? 0,
                BodyWords = StringUtils.CountWords(plainBody),
                AttachmentCount = attachments?.Count ?? 0,
                Outcome = outcome,
                Summary = outcome == ResponseSummaryOutcome.Summary ? summary : null
            };
        }

        private static string TurnText(string category, string topic, uint facts, bool alternate, bool response, int targetWords,
            out string summary)
        {
            summary = null;
            int seats = 12 + (int)(facts / 7 % 25);
            int pending = 2 + (int)(facts / 175 % 5);
            int ready = seats - pending;
            switch (category)
            {
                case "meeting-summary":
                    if (!response) return alternate
                        ? $"What did we decide in the {topic} readiness call? Pull out owners and deadlines."
                        : $"Recap yesterday's {topic} call for the people who missed it.";
                    summary = $"The {topic} team kept Monday's {seats}-person pilot. The service desk owns the {pending} outstanding access checks.";
                    return $"Decision: keep Monday's {seats}-person pilot for {topic}. Do not open it to the wider team yet.\n\n"
                        + $"- Service desk: clear the {pending} outstanding access checks by Friday noon.\n"
                        + "- Training lead: send the quick-start guide after the access list is confirmed.\n"
                        + "- Rollout lead: post a go/no-go in the pilot channel on Friday afternoon.";
                case "document-editing":
                    if (!response) return $"Tighten this {topic} update without promising a launch date: "
                        + $"\"We are currently in the process of setting up the pilot and still have {pending} access checks to carry out.\"";
                    summary = $"The rewrite keeps the {pending} open access checks for {topic} explicit and does not promise a launch date.";
                    return $"The {topic} pilot is being set up. {pending} access checks are still open. "
                        + "We will confirm the wider rollout date once the pilot is ready.";
                case "information-lookup":
                    if (!response) return alternate ? $"How many people are ready for {topic}?"
                        : $"What's blocking the {topic} pilot?";
                    summary = $"{ready} of {seats} seats are ready for {topic}; {pending} access checks remain.";
                    return $"The {topic} readiness tracker shows {ready} of {seats} pilot seats ready. "
                        + $"The service desk still needs to finish {pending} access checks.";
                case "content-drafting":
                    if (!response) return $"Draft a short email to the {topic} pilot leads. Ask them to verify the {seats}-person roster "
                        + "by Thursday and tell them where to flag missing access. Keep it friendly.";
                    summary = $"Drafts a message asking {topic} leads to confirm the {seats}-person roster by Thursday and flag missing access in the tracker.";
                    return $"Subject: Please check the {topic} pilot roster by Thursday\n\n"
                        + $"Hi team,\n\nCould you confirm the {seats} names on the pilot roster by Thursday afternoon? "
                        + "If someone can't open the pilot workspace, add their team and the missing permission to the access tracker. "
                        + "The service desk will use that list for Friday's checks.\n\nThanks for helping us get the first group ready.";
                case "analysis":
                    int planned = seats * 4;
                    int needed = pending * 2;
                    int buffer = (facts & 0x80000000u) == 0 ? pending : -pending;
                    int remaining = needed + buffer;
                    int used = planned - remaining;
                    if (!response) return $"For {topic}, we budgeted {planned} staff hours and used {used}. "
                        + $"How much is left? Is it enough for {pending} access checks at two hours each?";
                    string balance = buffer > 0 ? $"leaving {buffer} hours as a buffer." : $"so we're {-buffer} hours short.";
                    summary = $"{topic} has {remaining} staff hours left and needs {needed} for the access checks, {balance}";
                    return $"There are {remaining} staff hours left for {topic} ({planned} planned minus {used} used).\n\n"
                        + $"The {pending} remaining access checks need {needed} hours at two hours per check, {balance} "
                        + (buffer > 0 ? "Reserve the check time before allocating anything to the second group."
                            : "Ask the service desk for more time or reduce the pilot roster before Friday.");
                case "delegated-research":
                    int internalDays = 6 + pending, supplierDays = internalDays - 2;
                    if (!response) return $"Compare an internal rollout and a supplier-assisted rollout for {topic} using the pilot brief and quotes. "
                        + "Check timing, staffing and risks. Bring me a recommendation and what you'd verify next before we contact anyone.";
                    summary = $"Recommends the {internalDays}-day internal rollout for {topic}; the {supplierDays}-day supplier option depends on access approval.";
                    return $"Recommendation: run the {topic} pilot internally. Keep the supplier option as a fallback if the deadline moves.\n\n"
                        + $"Internal rollout: {internalDays} working days in the pilot brief. The training lead can run the first {seats} seats using the existing workspace.\n\n"
                        + $"Supplier-assisted rollout: {supplierDays} working days in the quote, but that estimate starts after guest access is approved. "
                        + "The quote doesn't cover onboarding a second group or support after handover.\n\n"
                        + (targetWords < 220 ? "" :
                            $"Evidence and assumptions: the tracker has {ready} seats ready and {pending} to check. The internal estimate includes those checks; "
                            + "the supplier estimate doesn't. Neither option has reserved time with the service desk. A two-day lead on paper could disappear "
                            + "if approval is late, so the dates aren't directly comparable yet.\n\n"
                            + "Decision criteria: keep the current owners, avoid creating a second support queue and have a rollback owner before the start. "
                            + "If the date becomes the priority, ask the rollout lead to confirm how much schedule risk the team can accept.\n\n")
                        + "Before deciding: confirm the internal staffing slot and whether the supplier can work without guest access. "
                        + "No supplier has been contacted.";
                case "delegated-problem-solving":
                    if (!response) return $"The {topic} tracker sent duplicate reminders. Diagnose it, try a fix on a copy, and show me the checks "
                        + "before changing the shared workflow.";
                    summary = $"In a copy of the {topic} tracker, deduplication reduced {seats + pending} input rows to {seats} reminders. The shared workflow was not changed.";
                    return $"I reproduced the duplicate reminders in a copy of the {topic} tracker. When the assignee changes, the export can contain both "
                        + "the previous row and the updated row for the same task.\n\n"
                        + $"I grouped the test rows by task ID and kept the latest update. The test produced {seats} reminders from {seats + pending} rows, "
                        + $"suppressing {pending} duplicates. A second run produced the same recipients."
                        + (targetWords < 180 ? "" :
                            "\n\nI also checked that two tasks with the same assignee still get separate reminders, and that rows missing a task ID go to the review list instead of being dropped.")
                        + "\n\nNo emails were sent and the shared workflow is unchanged. Review the dry-run recipient list before applying the change.";
                case "other":
                    return response ? (alternate ? "Of course. I'll use UK English." : "Glad I could help.")
                        : (alternate ? $"Please use UK English when we talk about {topic}." : $"That covers {topic} for today. Thank you!");
                default:
                    throw new ArgumentOutOfRangeException(nameof(category), category, "No synthetic conversation for this category.");
            }
        }

        public void Write(IDemoSink sink, long interactionId, DateTime createdUtc, DateTime capturedUtc,
            bool response, bool fullContent, bool summaries)
        {
            if (fullContent)
                sink.Write(DemoTables.InteractionBodies, interactionId, createdUtc,
                    (byte)(response ? ConversationInteractionKind.Response : ConversationInteractionKind.Prompt),
                    (byte)Original.Format, Original.Text.Length, ConversationContentCodec.Compress(Original.Text), capturedUtc);
            if (response && summaries)
                sink.Write(DemoTables.ResponseSummaries, interactionId, createdUtc, (byte)Outcome,
                    Summary, SyntheticConversationContent.ModelDeployment, capturedUtc);
        }
    }

    internal static class SyntheticConversationContent
    {
        internal const string ModelDeployment = "contoso-synthetic-summary-no-model";
        internal const int RetentionDays = 3650;

        // Historical fixtures cannot use the live capture procedures: those deliberately reject pre-opt-in messages.
        // Only the synthetic generators seed these rows directly; roles, read auditing and production capture stay intact.
        public static void WritePolicy(IDemoSink sink, bool fullContent, bool summaries, DateTime fromUtc,
            DateTime? coveredToUtc)
        {
            sink.Write(DemoTables.ConversationCaptureState, (byte)1, fullContent, summaries, RetentionDays,
                fullContent ? (object)fromUtc : null, summaries ? (object)fromUtc : null,
                summaries ? ModelDeployment : null, 365, coveredToUtc, coveredToUtc.HasValue ? (object)fromUtc : null);
        }
    }
}
