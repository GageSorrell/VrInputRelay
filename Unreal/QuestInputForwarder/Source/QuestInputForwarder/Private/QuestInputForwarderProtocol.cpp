/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Private/QuestInputForwarderProtocol
 *
 * @file      QuestInputForwarderProtocol.cpp
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#include "QuestInputForwarderProtocol.h"

#if QUEST_INPUT_FORWARDER_ENABLED

#include "Containers/StringConv.h"
#include "Dom/JsonObject.h"
#include "Policies/CondensedJsonPrintPolicy.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"
#include "Serialization/JsonWriter.h"

namespace QuestInputForwarderProtocol
{
	TArray<uint8> EncodeRequest(int32 Id, const FString& Command, const FString& DeviceId)
	{
		FString Json;
		const auto Writer = TJsonWriterFactory<TCHAR, TCondensedJsonPrintPolicy<TCHAR>>::Create(&Json);
		Writer->WriteObjectStart();
		Writer->WriteValue(TEXT("id"), Id);
		Writer->WriteValue(TEXT("command"), Command);
		if (Command == TEXT("device.select"))
		{
			Writer->WriteValue(TEXT("deviceId"), DeviceId);
		}
		Writer->WriteObjectEnd();
		Writer->Close();
		Json += TEXT('\n');

		const FTCHARToUTF8 Utf8(*Json);
		return TArray<uint8>(reinterpret_cast<const uint8*>(Utf8.Get()), Utf8.Length());
	}

	bool DecodeMessage(TArrayView<const uint8> Line, FQuestInputForwarderMessage& Out)
	{
		if (Line.IsEmpty())
		{
			return false;
		}
		const FUTF8ToTCHAR Text(reinterpret_cast<const UTF8CHAR*>(Line.GetData()), Line.Num());
		TSharedPtr<FJsonObject> Object;
		if (!FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(FString(Text.Length(), Text.Get())), Object) || !Object)
		{
			return false;
		}

		FString Type;
		Object->TryGetStringField(TEXT("type"), Type);
		Out = {};
		Out.Object = Object;
		if (Type == TEXT("response"))
		{
			const TSharedPtr<FJsonObject>* Payload = nullptr;
			Out.Type = FQuestInputForwarderMessage::EType::Response;
			return Object->TryGetNumberField(TEXT("id"), Out.Number) && Out.Number > 0 &&
				Object->TryGetBoolField(TEXT("ok"), Out.bOk) &&
				Object->TryGetObjectField(Out.bOk ? TEXT("result") : TEXT("error"), Payload);
		}
		if (Type == TEXT("event"))
		{
			FString Event;
			Object->TryGetStringField(TEXT("event"), Event);
			if (Event == TEXT("hello"))
			{
				return Object->TryGetNumberField(TEXT("protocol"), Out.Number);
			}
			if (Event == TEXT("state"))
			{
				Out.Type = FQuestInputForwarderMessage::EType::State;
				return true;
			}
		}
		return false;
	}

	bool FFramer::Append(TArrayView<const uint8> Bytes, TFunctionRef<void(TArrayView<const uint8>)> OnLine)
	{
		int32 Start = 0;
		while (Start < Bytes.Num())
		{
			int32 End = Start;
			while (End < Bytes.Num() && Bytes[End] != '\n')
			{
				++End;
			}
			if (Partial.Num() + End - Start > MaxFrameBytes)
			{
				return false;
			}
			Partial.Append(Bytes.GetData() + Start, End - Start);
			if (End < Bytes.Num())
			{
				OnLine(Partial);
				Partial.Reset();
			}
			Start = End + 1;
		}
		return true;
	}
}

#endif
