/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Public/QuestInputForwarderModule
 *
 * @file      QuestInputForwarderModule.h
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#pragma once

#include "Logging/LogMacros.h"
#include "Modules/ModuleInterface.h"
#include "Templates/SharedPointer.h"

QUESTINPUTFORWARDER_API DECLARE_LOG_CATEGORY_EXTERN(LogQuestInputForwarder, Log, All);

class FQuestInputForwarderClient;

class QUESTINPUTFORWARDER_API FQuestInputForwarderModule : public IModuleInterface
{
public:
#if QUEST_INPUT_FORWARDER_ENABLED
	virtual bool SupportsDynamicReloading() override { return false; }
	virtual void ShutdownModule() override;
	TSharedRef<FQuestInputForwarderClient> GetClient();

private:
	TSharedPtr<FQuestInputForwarderClient> Client;
#endif
};
