using System.Globalization;

namespace SecurityPolicy.Application.Assistant;

/// <summary>
/// Fixed replies for messages that need no documents (greetings, thanks, help, out-of-scope requests). They are
/// written here rather than generated so that a conversational turn can never contain an ungrounded policy claim.
/// </summary>
public static class ConversationalReplies
{
    public static string For(QueryPlan plan, string language, int documentCount)
    {
        bool ar = language == "ar";
        return plan.Intent switch
        {
            QueryIntent.AssistantHelp => ar
                ? $"أجيب عن الأسئلة باستخدام المستندات التي يُسمح لك بقراءتها فقط ({Count(documentCount, true)})، مثل سياسات وإجراءات ومعايير الأمن والأطر الخارجية مثل NIST. كل إجابة تتضمن مصادرها حتى تتمكن من التحقق منها. يمكنك طرح أسئلة متابعة، أو أن تطلب مني التحقق من إجابة أو شرحها، بالعربية أو الإنجليزية. وإذا لم تغطِّ المستندات موضوعًا ما، فسأخبرك بذلك بدلًا من التخمين."
                : $"I answer questions using only the documents you are allowed to read ({Count(documentCount, false)}): security policies, procedures, standards and frameworks such as NIST. Every answer cites its sources so you can check them. You can ask follow-up questions, ask me to verify or explain an answer, and ask in English or Arabic. If the documents don't cover something, I'll tell you instead of guessing.",
            QueryIntent.OutOfScope => ar
                ? "أستطيع المساعدة فقط في الأسئلة المتعلقة بسياسات الأمن وإجراءاته ومعاييره في المؤسسة والأطر ذات الصلة، لذلك لا يمكنني المساعدة في هذا الطلب. يمكنك مثلًا أن تسأل عن كيفية الإبلاغ عن حادث أمني."
                : "I can only help with questions about the organization's security policies, procedures, standards and related frameworks, so I can't help with that request. You could ask, for example, how to report a security incident.",
            _ => plan.SmallTalk switch
            {
                SmallTalkKind.Greeting => ar
                    ? "مرحبًا! يمكنني الإجابة عن أسئلتك حول سياسات الأمن والإجراءات والمعايير والأطر المتاحة لك، مثل قواعد كلمات المرور أو الإبلاغ عن الحوادث أو ضابط محدد من NIST. بماذا يمكنني مساعدتك؟"
                    : "Hello! I can answer questions about the security policies, procedures, standards and frameworks available to you — for example password rules, incident reporting or a specific NIST control. What would you like to know?",
                SmallTalkKind.Thanks => ar
                    ? "على الرحب والسعة! أخبرني إذا كان لديك أي سؤال آخر حول السياسات."
                    : "You're welcome! Let me know if you have any other questions about the policies.",
                SmallTalkKind.Farewell => ar
                    ? "إلى اللقاء! يسعدني مساعدتك في أي وقت لديك فيه سؤال عن سياسات الأمن."
                    : "Goodbye! Come back any time you have a question about the security policies.",
                _ => ar
                    ? "يسعدني ذلك. هل هناك شيء آخر تود معرفته عن السياسات؟"
                    : "Glad to help. Is there anything else you'd like to know about the policies?"
            }
        };
    }

    private static string Count(int documents, bool arabic) => arabic
        ? (documents == 1 ? "مستند واحد حاليًا" : documents.ToString(CultureInfo.InvariantCulture) + " مستندات حاليًا")
        : documents == 1 ? "currently 1 document" : documents.ToString(CultureInfo.InvariantCulture) + " documents currently";
}
