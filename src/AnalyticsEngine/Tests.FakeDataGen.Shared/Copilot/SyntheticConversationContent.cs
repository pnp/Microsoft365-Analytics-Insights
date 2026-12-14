using Common.Entities.ConversationContent;
using DataUtils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Net;
using System.Text;
using Tests.FakeDataGen.Demo;

namespace Tests.FakeDataGen.Copilot
{
    internal sealed class SyntheticConversationMessage
    {
        private static readonly string[] Topics =
        {
            "Contoso quarterly budget", "Contoso onboarding checklist", "Contoso project plan",
            "Contoso meeting actions", "Contoso product research", "Contoso training guide",
            "Contoso Προϋπολογισμός 2027"
        };

        public ConversationContentOriginal Original { get; private set; }
        public int BodyChars { get; private set; }
        public int BodyWords { get; private set; }
        public int InlineAttachments { get; private set; }
        public ResponseSummaryOutcome Outcome { get; private set; }
        public string Summary { get; private set; }

        public static SyntheticConversationMessage Create(string category, int ordinal, bool response, int targetWords)
        {
            string topic = Topics[ordinal % Topics.Length];
            var outcome = response && ordinal % 23 == 0 ? ResponseSummaryOutcome.NothingToSummarise
                : response && ordinal % 29 == 0 ? ResponseSummaryOutcome.Refused : ResponseSummaryOutcome.Summary;
            string text;
            if (outcome == ResponseSummaryOutcome.NothingToSummarise) text = string.Empty;
            else if (outcome == ResponseSummaryOutcome.Refused)
                text = "This synthetic request cannot be completed under the Contoso demo policy.";
            else
            {
                var start = response
                    ? $"Synthetic answer for {topic}, example {ordinal}. The draft identifies the milestones, owners and next steps."
                    : $"For this synthetic {category} exercise, review {topic}, example {ordinal}, and explain the next steps.";
                const string detail = " Use only fictional Contoso information, compare the proposed options, explain the assumptions and list the actions for review.";
                var builder = new StringBuilder(start);
                int words = StringUtils.CountWords(start), detailWords = StringUtils.CountWords(detail);
                while (words < targetWords) { builder.Append(detail); words += detailWords; }
                text = builder.ToString();
            }

            string body = text, type = "text";
            var attachments = new JArray();
            if (ordinal % 3 == 1)
            {
                type = "html";
                body = "<p>" + WebUtility.HtmlEncode(text) + "</p>";
            }
            else if (ordinal % 3 == 2 && text.Length > 0)
            {
                attachments.Add(new JObject
                {
                    ["attachmentId"] = "contoso-inline",
                    ["contentType"] = ConversationContentRendering.AdaptiveCardContentType,
                    ["name"] = "Contoso synthetic answer",
                    ["content"] = new JObject
                    {
                        ["type"] = "AdaptiveCard",
                        ["body"] = new JArray(new JObject
                        {
                            ["type"] = "TextBlock",
                            ["id"] = ConversationContentRendering.MessageTextBlockId,
                            ["text"] = response ? text : "Synthetic reference: " + topic
                        })
                    }.ToString(Formatting.None)
                });
                if (response) body = "<attachment id=\"contoso-inline\"></attachment>";
            }
            var plainBody = StringUtils.StripHtmlToPlainText(body);
            return new SyntheticConversationMessage
            {
                Original = ConversationContentRendering.BuildOriginal(type, body, attachments),
                BodyChars = plainBody?.Length ?? 0,
                BodyWords = StringUtils.CountWords(plainBody),
                InlineAttachments = attachments.Count,
                Outcome = outcome,
                Summary = outcome == ResponseSummaryOutcome.Summary && response
                    ? "Synthetic summary: " + topic + " milestones, assumptions and next actions." : null
            };
        }

        public void Write(IDemoSink sink, int interactionId, DateTime createdUtc, DateTime capturedUtc,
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
