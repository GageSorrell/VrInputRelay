/**
 *
 *
 * @module VrInputRelay/QuestInputForwarderEditor/Private/QuestInputForwarderSettings
 *
 * @file      QuestInputForwarderSettings.h
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#pragma once

#include "Engine/DeveloperSettings.h"
#include "UObject/SoftObjectPath.h"
#include "QuestInputForwarderSettings.generated.h"

UCLASS(Config=EditorPerProjectUserSettings, meta=(DisplayName="Quest Input Forwarder"))
class UQuestInputForwarderSettings : public UDeveloperSettings
{
	GENERATED_BODY()

public:
	virtual FName GetCategoryName() const override { return TEXT("Plugins"); }

	UPROPERTY(Config, EditAnywhere, Category="Play in Editor", meta=(DisplayName="Forward keyboard during VR Preview"))
	bool bForwardDuringVRPreview = false;

	UPROPERTY(Config, EditAnywhere, Category="Application", meta=(FilePathFilter="exe"))
	FFilePath AppPathOverride;
};
