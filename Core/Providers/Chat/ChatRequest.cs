using System.Net.Http;
using Newtonsoft.Json.Linq;
using VPetLLM.Core.Tools;
using VPetLLM.Utils.Common;

namespace VPetLLM.Core.Providers.Chat;

// 普通请求直接写 JSON，只有需要修改字段的请求才展开为 JObject。
// 工具循环自己序列化每轮消息，不为它提前编码另一份完整请求。
internal readonly struct ChatRequest(object data, Setting.ThinkingEffort effort, ReasoningApiStyle style)
{
    public string Serialize() => effort == Setting.ThinkingEffort.Default
        ? JsonConvert.SerializeObject(data, Formatting.None)
        : CreatePayload().ToString(Formatting.None);

    public StringContent ToContent() => new(Serialize(), Encoding.UTF8, "application/json");

    private JObject CreatePayload()
    {
        var payload = JObject.FromObject(data);
        ReasoningEffortHelper.Apply(payload, effort, style);
        return payload;
    }

    public JObject WithTools(NativeToolSession session)
    {
        var payload = CreatePayload();
        if (style == ReasoningApiStyle.Gemini)
        {
            // Gemini 原生协议由端点决定是否流式，不发送 stream 字段。
            session.AttachGeminiTools(payload);
            return payload;
        }
        if (style == ReasoningApiStyle.OpenAIResponses) session.AttachOpenAiResponsesTools(payload);
        else session.AttachOpenAiTools(payload);
        payload["stream"] = false;
        return payload;
    }
}

// 五种渠道共用的纯文本消息。直接写 role/content，避免为每条消息生成匿名对象并做契约查找。
// JsonTextWriter 和用于工具请求的 JTokenWriter 都能走这条路径，转义由原来的序列化器负责。
[Newtonsoft.Json.JsonConverter(typeof(TextMessages.Converter))]
internal sealed class TextMessages(List<Message> history)
{
    private readonly List<Message> _history = history;

    public sealed class Converter : Newtonsoft.Json.JsonConverter<TextMessages>
    {
        public override void WriteJson(Newtonsoft.Json.JsonWriter writer, TextMessages? value, Newtonsoft.Json.JsonSerializer serializer)
        {
            if (value is null) { writer.WriteNull(); return; }
            writer.WriteStartArray();
            foreach (var message in value._history)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("role");
                writer.WriteValue(message.Role);
                writer.WritePropertyName("content");
                writer.WriteValue(message.DisplayContent);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        public override bool CanRead => false;
        public override TextMessages ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, TextMessages? existingValue,
            bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer) => throw new NotSupportedException();
    }
}
