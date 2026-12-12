/**
 *
 *
 * @module VrInputRelay/QuestInputForwarderEditor/Private/QuestInputForwarderEditorModule
 *
 * @file      QuestInputForwarderEditorModule.cpp
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#include "QuestInputForwarderSettings.h"

#include "Modules/ModuleManager.h"

#if QUEST_INPUT_FORWARDER_ENABLED

#include "Framework/MultiBox/MultiBoxBuilder.h"
#include "Framework/Notifications/NotificationManager.h"
#include "LevelEditor.h"
#include "QuestInputForwarderClient.h"
#include "QuestInputForwarderModule.h"
#include "Styling/AppStyle.h"
#include "Widgets/Layout/SBox.h"
#include "Widgets/Notifications/SNotificationList.h"

#define LOCTEXT_NAMESPACE "QuestInputForwarderEditor"

namespace
{
	FText ReadinessText(const FString& Readiness)
	{
		if (Readiness == TEXT("ready")) { return LOCTEXT("Ready", "Ready"); }
		if (Readiness == TEXT("disconnected")) { return LOCTEXT("Disconnected", "Disconnected"); }
		if (Readiness == TEXT("notEncrypted")) { return LOCTEXT("NotEncrypted", "Not encrypted"); }
		if (Readiness == TEXT("notificationFailed")) { return LOCTEXT("NotificationFailed", "Notification failed"); }
		if (Readiness == TEXT("suspended")) { return LOCTEXT("Suspended", "Suspended"); }
		if (Readiness == TEXT("noSubscription")) { return LOCTEXT("NoSubscription", "No subscription"); }
		return LOCTEXT("Unresolved", "Unresolved");
	}

	class SQuestInputForwarderHeadsets : public SCompoundWidget
	{
	public:
		SLATE_BEGIN_ARGS(SQuestInputForwarderHeadsets) {}
		SLATE_END_ARGS()

		void Construct(const FArguments&, TSharedRef<FQuestInputForwarderClient> InClient)
		{
			Client = InClient;
			ChildSlot[SAssignNew(Content, SBox)];
			InClient->OnStatusChanged.AddSP(this, &SQuestInputForwarderHeadsets::Rebuild);
			Rebuild();
		}

	private:
		void Rebuild()
		{
			const TSharedPtr<FQuestInputForwarderClient> Pinned = Client.Pin();
			if (!Pinned)
			{
				return;
			}
			FMenuBuilder Menu(false, nullptr, nullptr, false, &FAppStyle::Get(), false);
			auto Placeholder = [&Menu](const FText& Label)
			{
				Menu.AddMenuEntry(Label, FText::GetEmpty(), FSlateIcon(),
					FUIAction(FExecuteAction(), FCanExecuteAction::CreateLambda([] { return false; })));
			};

			const FQuestInputForwarderStatus& Status = Pinned->GetStatus();
			if (Status.Connection == EQuestInputForwarderConnection::Disconnected)
			{
				Placeholder(LOCTEXT("NotRunning", "App isn't running"));
				Menu.AddMenuEntry(
					LOCTEXT("Launch", "Launch Quest Input Forwarder"),
					LOCTEXT("LaunchTooltip", "Start the app in the Windows notification area."),
					FSlateIcon(),
					FUIAction(FExecuteAction::CreateLambda([Weak = Client]
					{
						if (const auto Target = Weak.Pin())
						{
							Target->EnsureApp(GetDefault<UQuestInputForwarderSettings>()->AppPathOverride.FilePath);
						}
					})));
			}
			else if (Status.Connection == EQuestInputForwarderConnection::Connecting || !Status.bHasState || !Status.bHasHeadsets)
			{
				Placeholder(LOCTEXT("Connecting", "Connecting..."));
			}
			else if (Status.Headsets.IsEmpty())
			{
				Placeholder(LOCTEXT("NoHeadsets", "No paired headsets"));
			}
			else
			{
				for (const FQuestInputForwarderHeadsetInfo& Headset : Status.Headsets)
				{
					const FText Name = Headset.Name.IsEmpty() ? LOCTEXT("UnnamedHeadset", "Unnamed headset") : FText::AsCultureInvariant(Headset.Name);
					Menu.AddMenuEntry(
						FText::Format(LOCTEXT("HeadsetLabel", "{0} ({1})"), Name, ReadinessText(Headset.Readiness)),
						LOCTEXT("SelectTooltip", "Select this headset for keyboard forwarding."),
						FSlateIcon(),
						FUIAction(
							FExecuteAction::CreateLambda([Weak = Client, Id = Headset.Id]
							{
								if (const auto Target = Weak.Pin())
								{
									Target->SelectHeadset(Id);
								}
							}),
							FCanExecuteAction::CreateLambda([Weak = Client]
							{
								const auto Target = Weak.Pin();
								return Target && Target->GetStatus().Connection == EQuestInputForwarderConnection::Connected &&
									!Target->GetStatus().bSessionActive;
							}),
							FIsActionChecked::CreateLambda([bSelected = Headset.bSelected] { return bSelected; })),
						NAME_None, EUserInterfaceActionType::RadioButton);
				}
			}
			Content->SetContent(Menu.MakeWidget());
		}

		TWeakPtr<FQuestInputForwarderClient> Client;
		TSharedPtr<SBox> Content;
	};

	TSharedRef<SWidget> MakeMenu(TWeakPtr<FQuestInputForwarderClient> WeakClient)
	{
		FMenuBuilder Menu(false, nullptr);
		Menu.BeginSection(TEXT("QuestInputPIE"), LOCTEXT("PIEHeading", "Play in Editor"));
		Menu.AddMenuEntry(
			LOCTEXT("ForwardDuringVRPreview", "Forward keyboard during VR Preview"),
			LOCTEXT("VRPreviewTooltip", "Windows typing is captured until Play in Editor ends or you press Ctrl+Alt+F12."),
			FSlateIcon(),
			FUIAction(
				FExecuteAction::CreateLambda([]
				{
					UQuestInputForwarderSettings* Settings = GetMutableDefault<UQuestInputForwarderSettings>();
					Settings->bForwardDuringVRPreview = !Settings->bForwardDuringVRPreview;
					Settings->SaveConfig();
				}),
				FCanExecuteAction(),
				FIsActionChecked::CreateLambda([] { return GetDefault<UQuestInputForwarderSettings>()->bForwardDuringVRPreview; })),
			NAME_None, EUserInterfaceActionType::ToggleButton);
		Menu.EndSection();

		if (const auto Client = WeakClient.Pin())
		{
			Client->RefreshHeadsets();
			Menu.BeginSection(TEXT("QuestInputHeadsets"), LOCTEXT("HeadsetsHeading", "Headsets"));
			Menu.AddWidget(SNew(SQuestInputForwarderHeadsets, Client.ToSharedRef()), FText::GetEmpty(), true, false);
			Menu.EndSection();
		}
		return Menu.MakeWidget();
	}

	void ShowFailure(const FString& Error)
	{
		FNotificationInfo Info(FText::FromString(Error));
		Info.ExpireDuration = 6.0f;
		if (const auto Notification = FSlateNotificationManager::Get().AddNotification(Info))
		{
			Notification->SetCompletionState(SNotificationItem::CS_Fail);
		}
	}
}

class FQuestInputForwarderEditorModule : public IModuleInterface
{
public:
	virtual bool SupportsDynamicReloading() override { return false; }

	virtual void StartupModule() override
	{
		auto& Runtime = FModuleManager::LoadModuleChecked<FQuestInputForwarderModule>(TEXT("QuestInputForwarder"));
		Client = Runtime.GetClient();
		FailureHandle = Client->OnFailure.AddStatic(&ShowFailure);

		auto& LevelEditor = FModuleManager::LoadModuleChecked<FLevelEditorModule>(TEXT("LevelEditor"));
		Extender = MakeShared<FExtender>();
		Extender->AddToolBarExtension(TEXT("Play"), EExtensionHook::After, nullptr,
			FToolBarExtensionDelegate::CreateLambda([Weak = TWeakPtr<FQuestInputForwarderClient>(Client)](FToolBarBuilder& Toolbar)
			{
				Toolbar.SetLabelVisibility(EVisibility::Visible);
				Toolbar.AddComboButton(FUIAction(), FOnGetContent::CreateStatic(&MakeMenu, Weak),
					LOCTEXT("ToolbarLabel", "Quest Input"),
					LOCTEXT("ToolbarTooltip", "Manage Quest Input Forwarder and choose a headset."),
					FSlateIcon(FAppStyle::GetAppStyleSetName(), "Icons.Settings"));
			}));
		PRAGMA_DISABLE_DEPRECATION_WARNINGS
		LevelEditor.GetToolBarExtensibilityManager()->AddExtender(Extender);
		PRAGMA_ENABLE_DEPRECATION_WARNINGS

		Client->Observe();
	}

	virtual void ShutdownModule() override
	{
		if (auto* LevelEditor = FModuleManager::GetModulePtr<FLevelEditorModule>(TEXT("LevelEditor")))
		{
			PRAGMA_DISABLE_DEPRECATION_WARNINGS
			LevelEditor->GetToolBarExtensibilityManager()->RemoveExtender(Extender);
			PRAGMA_ENABLE_DEPRECATION_WARNINGS
		}
		if (Client)
		{
			Client->OnFailure.Remove(FailureHandle);
			Client.Reset();
		}
		Extender.Reset();
	}

private:
	TSharedPtr<FQuestInputForwarderClient> Client;
	TSharedPtr<FExtender> Extender;
	FDelegateHandle FailureHandle;
};

#undef LOCTEXT_NAMESPACE

#else
using FQuestInputForwarderEditorModule = FDefaultModuleImpl;
#endif

IMPLEMENT_MODULE(FQuestInputForwarderEditorModule, QuestInputForwarderEditor)
