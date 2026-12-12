/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Private/QuestInputForwarderProtocol
 *
 * @file      QuestInputForwarderProtocol.h
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#pragma once

#include "CoreMinimal.h"

#if QUEST_INPUT_FORWARDER_ENABLED

class FJsonObject;

struct FQuestInputForwarderMessage
{
	enum class EType : uint8 { Hello, State, Response };

	EType Type = EType::Hello;
	int32 Number = 0;
	bool bOk = false;
	TSharedPtr<FJsonObject> Object;
};

namespace QuestInputForwarderProtocol
{
	constexpr int32 Version = 1;
	constexpr int32 MaxFrameBytes = 256 * 1024;

	TArray<uint8> EncodeRequest(int32 Id, const FString& Command, const FString& DeviceId);
	bool DecodeMessage(TArrayView<const uint8> Line, FQuestInputForwarderMessage& Out);

	/** Keeps partial UTF-8 frames intact across arbitrary pipe reads. */
	class FFramer
	{
	public:
		bool Append(TArrayView<const uint8> Bytes, TFunctionRef<void(TArrayView<const uint8>)> OnLine);

	private:
		TArray<uint8> Partial;
	};
}

#endif
