using System;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace DialogueReplyFixture;

public sealed class Entry : IMod, IUiExtension
{
    private ModContext context;
    public string Id => "dialogue-reply-fixture";
    public int ApiVersion => 1;

    public void Initialize(ModContext context)
    {
        this.context = context;
        context.AddUi(this);
    }

    public void Register(UiRegistration ui) => ui.AddDialogueReplies(talk => new[]
    {
        new UiDialogueReply("¿Podrías explicarme qué pasó con la caravana y dónde puedo encontrar a los viajeros cuando amanezca?",
            () => context.Log("Fixture reply one invoked.")),
        new UiDialogueReply("Gracias. Hasta luego.", () => {
            context.Log("Fixture reply two invoked.");
            talk.Leave();
        }),
    });
}
