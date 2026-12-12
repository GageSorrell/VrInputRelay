/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Private/QuestInputForwarderModule
 *
 * @file      QuestInputForwarderModule.cpp
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#include "QuestInputForwarderModule.h"

#include "Modules/ModuleManager.h"
#include "QuestInputForwarderClient.h"

DEFINE_LOG_CATEGORY(LogQuestInputForwarder);
IMPLEMENT_MODULE(FQuestInputForwarderModule, QuestInputForwarder)

#if QUEST_INPUT_FORWARDER_ENABLED

TSharedRef<FQuestInputForwarderClient> FQuestInputForwarderModule::GetClient()
{
	check(IsInGameThread());
	if (!Client)
	{
		Client = MakeShared<FQuestInputForwarderClient>();
	}
	return Client.ToSharedRef();
}

void FQuestInputForwarderModule::ShutdownModule()
{
	if (Client)
	{
		Client->Shutdown();
		Client.Reset();
	}
}

#endif
