/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Private/QuestInputForwarderTests
 *
 * @file      QuestInputForwarderTests.cpp
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#include "QuestInputForwarderClient.h"

#if QUEST_INPUT_FORWARDER_ENABLED && WITH_DEV_AUTOMATION_TESTS

#include "Containers/StringConv.h"
#include "Dom/JsonObject.h"
#include "Misc/AutomationTest.h"
#include "Misc/Guid.h"
#include "QuestInputForwarderProtocol.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"

namespace
{
	constexpr EAutomationTestFlags Flags = EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter;
	using EMessageType = FQuestInputForwarderMessage::EType;

	TArrayView<const uint8> Bytes(const ANSICHAR* String)
	{
		return MakeArrayView(reinterpret_cast<const uint8*>(String), FCStringAnsi::Strlen(String));
	}

	class FFakePipe
	{
	public:
		explicit FFakePipe(const FString& Name)
			: Pipe(::CreateNamedPipeW(*Name, PIPE_ACCESS_DUPLEX, PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_NOWAIT,
				1, 8192, 8192, 0, nullptr))
		{
		}

		~FFakePipe() { Close(); }

		bool IsValid() const { return Pipe != INVALID_HANDLE_VALUE; }

		void Close()
		{
			if (IsValid())
			{
				::CloseHandle(Pipe);
				Pipe = INVALID_HANDLE_VALUE;
			}
		}

		bool Accept()
		{
			return ::ConnectNamedPipe(Pipe, nullptr) || ::GetLastError() == ERROR_PIPE_CONNECTED;
		}

		bool Write(const FString& Line)
		{
			const FTCHARToUTF8 Data(*Line);
			DWORD Count = 0;
			return ::WriteFile(Pipe, Data.Get(), Data.Length(), &Count, nullptr) && Count == static_cast<DWORD>(Data.Length());
		}

		void Read(TFunctionRef<void(const FJsonObject&)> OnRequest)
		{
			uint8 Buffer[8192];
			DWORD Count = 0;
			while (::ReadFile(Pipe, Buffer, sizeof(Buffer), &Count, nullptr) && Count > 0)
			{
				Framer.Append(MakeArrayView(Buffer, Count), [&](TArrayView<const uint8> Line)
				{
					const FUTF8ToTCHAR Text(reinterpret_cast<const UTF8CHAR*>(Line.GetData()), Line.Num());
					TSharedPtr<FJsonObject> Request;
					if (FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(FString(Text.Length(), Text.Get())), Request))
					{
						OnRequest(*Request);
					}
				});
			}
		}

	private:
		HANDLE Pipe;
		QuestInputForwarderProtocol::FFramer Framer;
	};

	class FExerciseControlPipe final : public IAutomationLatentCommand
	{
	public:
		explicit FExerciseControlPipe(FAutomationTestBase& InTest)
			: Test(InTest),
			  Name(TEXT("\\\\.\\pipe\\QuestInputForwarder.Test.") + FGuid::NewGuid().ToString()),
			  Server(Name), Client(MakeShared<FQuestInputForwarderClient>(Name))
		{
		}

		~FExerciseControlPipe() { Client->Shutdown(); }

		bool Update() override
		{
			if (Deadline == 0)
			{
				if (!Test.TestTrue(TEXT("Fake pipe created"), Server.IsValid()))
				{
					return true;
				}
				Deadline = FPlatformTime::Seconds() + 15;
				Client->Observe();
			}
			if (FPlatformTime::Seconds() >= Deadline)
			{
				Test.AddError(FString::Printf(TEXT("Fake pipe test timed out at step %d."), Step));
				return true;
			}
			if (Step == 0)
			{
				if (!Server.Accept())
				{
					return false;
				}
				Test.TestEqual(TEXT("Pipe is not connected before hello"), Client->GetStatus().Connection,
					EQuestInputForwarderConnection::Connecting);
				Test.TestTrue(TEXT("Hello written"), Server.Write(TEXT("{\"type\":\"event\",\"event\":\"hello\",\"protocol\":1}\r\n")));
				Step = 1;
			}
			if (Server.IsValid())
			{
				Server.Read([this](const FJsonObject& Request) { HandleRequest(Request); });
			}

			const FQuestInputForwarderStatus& Status = Client->GetStatus();
			if (Step == 1 && Status.bHasHeadsets)
			{
				if (!Test.TestEqual(TEXT("Initial headset count"), Status.Headsets.Num(), 2))
				{
					return true;
				}
				Test.TestEqual(TEXT("Selected headset is first"), Status.Headsets[0].Id, FString(TEXT("b")));
				Test.TestTrue(TEXT("First headset is checked"), Status.Headsets[0].bSelected);
				Client->SelectHeadset(TEXT("a"));
				Step = 2;
			}
			else if (Step == 2 && Status.bSessionActive && Status.Headsets.Num() == 2 &&
				Status.Headsets[0].Readiness == TEXT("ready"))
			{
				Test.TestEqual(TEXT("State event reorders headsets"), Status.Headsets[0].Id, FString(TEXT("a")));
				Test.TestEqual(TEXT("State event carries session origin"), Status.Origin, FString(TEXT("remote")));
				Client->SelectHeadset(TEXT("b"));
				Start = Client->Request(TEXT("session.start"));
				Stop = Client->Request(TEXT("session.stop"));
				Step = 3;
			}
			else if (Step == 3 && Start.IsReady() && Stop.IsReady())
			{
				Test.TestEqual(TEXT("Selection blocked during active session"), SelectCount, 1);
				const FQuestInputForwarderReply StartReply = Start.Get();
				Test.TestFalse(TEXT("Start reply matched by id"), StartReply.bOk);
				Test.TestEqual(TEXT("Error message delivered"), StartReply.Error, FString(TEXT("Already active")));
				Test.TestTrue(TEXT("Stop reply matched by id"), Stop.Get().bOk);
				Disconnected = Client->Request(TEXT("status"));
				Server.Close();
				Step = 4;
			}
			else if (Step == 4 && Disconnected.IsReady() && Status.Connection == EQuestInputForwarderConnection::Disconnected)
			{
				Test.TestFalse(TEXT("An outstanding request fails on disconnect"), Disconnected.Get().bOk);
				Test.TestTrue(TEXT("Disconnected clears cached headsets"), Status.Headsets.IsEmpty());
				return true;
			}
			return false;
		}

	private:
		void Reply(int32 Id, const TCHAR* Payload, bool bOk = true)
		{
			Test.TestTrue(TEXT("Fake response written"), Server.Write(FString::Printf(
				TEXT("{\"type\":\"response\",\"id\":%d,\"ok\":%s,\"%s\":%s}\n"),
				Id, bOk ? TEXT("true") : TEXT("false"), bOk ? TEXT("result") : TEXT("error"), Payload)));
		}

		void HandleRequest(const FJsonObject& Request)
		{
			const int32 Id = Request.GetIntegerField(TEXT("id"));
			const FString Command = Request.GetStringField(TEXT("command"));
			if (Command == TEXT("status"))
			{
				Reply(Id, TEXT("{\"selectedDeviceId\":\"b\",\"session\":\"idle\",\"devices\":[")
					TEXT("{\"id\":\"a\",\"name\":\"Quest A\",\"readiness\":\"disconnected\"},")
					TEXT("{\"id\":\"b\",\"name\":\"Quest B\",\"readiness\":\"disconnected\"}]}"));
			}
			else if (Command == TEXT("device.select"))
			{
				++SelectCount;
				Test.TestEqual(TEXT("Selection uses deviceId"), Request.GetStringField(TEXT("deviceId")), FString(TEXT("a")));
				Reply(Id, TEXT("{\"device\":{\"id\":\"a\"}}"));
				Test.TestTrue(TEXT("State event written"), Server.Write(
					TEXT("{\"type\":\"event\",\"event\":\"state\",\"session\":\"active\",\"selectedDeviceId\":\"a\",\"origin\":\"remote\"}\n")));
			}
			else if (Command == TEXT("devices.list"))
			{
				Reply(Id, TEXT("{\"devices\":[{\"id\":\"b\",\"readiness\":\"notEncrypted\"},")
					TEXT("{\"id\":\"a\",\"readiness\":\"ready\",\"paired\":true,\"connected\":true}]}"));
			}
			else if (Command == TEXT("session.start"))
			{
				StartId = Id;
			}
			else if (Command == TEXT("session.stop"))
			{
				Reply(Id, TEXT("{}"));
				Reply(StartId, TEXT("{\"code\":\"SessionActive\",\"message\":\"Already active\"}"), false);
			}
			else
			{
				Test.AddError(FString::Printf(TEXT("Unexpected fake pipe request %s"), *Command));
			}
		}

		FAutomationTestBase& Test;
		FString Name;
		FFakePipe Server;
		TSharedRef<FQuestInputForwarderClient> Client;
		TFuture<FQuestInputForwarderReply> Start;
		TFuture<FQuestInputForwarderReply> Stop;
		TFuture<FQuestInputForwarderReply> Disconnected;
		double Deadline = 0;
		int32 Step = 0;
		int32 StartId = 0;
		int32 SelectCount = 0;
	};
}

#include "Windows/HideWindowsPlatformTypes.h"

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FQuestInputForwarderCodecTest, "QuestInputForwarder.Protocol.NDJSON", Flags)

bool FQuestInputForwarderCodecTest::RunTest(const FString& Parameters)
{
	using namespace QuestInputForwarderProtocol;
	const FString DeviceId = TEXT("Quest \"A\"\n\u00E9");
	const TArray<uint8> Request = EncodeRequest(42, TEXT("device.select"), DeviceId);
	TestEqual(TEXT("Request ends with LF"), Request.Last(), uint8('\n'));
	const FUTF8ToTCHAR Text(reinterpret_cast<const UTF8CHAR*>(Request.GetData()), Request.Num());
	TSharedPtr<FJsonObject> Object;
	if (TestTrue(TEXT("Encoded request is JSON"),
		FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(FString(Text.Length(), Text.Get())), Object)))
	{
		TestEqual(TEXT("Request id"), Object->GetIntegerField(TEXT("id")), 42);
		TestEqual(TEXT("Command"), Object->GetStringField(TEXT("command")), FString(TEXT("device.select")));
		TestEqual(TEXT("Device id keeps Unicode and escapes"), Object->GetStringField(TEXT("deviceId")), DeviceId);
		TestEqual(TEXT("Request has only protocol fields"), Object->Values.Num(), 3);
	}

	FFramer Framer;
	TArray<FQuestInputForwarderMessage> Messages;
	auto AddLine = [this, &Messages](TArrayView<const uint8> Line)
	{
		FQuestInputForwarderMessage Message;
		if (TestTrue(TEXT("Framed message decoded"), DecodeMessage(Line, Message)))
		{
			Messages.Add(MoveTemp(Message));
		}
	};
	Framer.Append(Bytes("{\"type\":\"event\",\"event\":\"state\",\"reason\":\"Caf\xc3"), AddLine);
	TestTrue(TEXT("Partial line is buffered"), Messages.IsEmpty());
	Framer.Append(Bytes("\xa9\"}\r\n{\"type\":\"response\",\"id\":42,\"ok\":true,\"result\":{}}\n"), AddLine);
	if (TestEqual(TEXT("Two lines decoded across read boundaries"), Messages.Num(), 2))
	{
		TestEqual(TEXT("State recognized"), Messages[0].Type, EMessageType::State);
		TestEqual(TEXT("Split UTF-8 sequence restored"), Messages[0].Object->GetStringField(TEXT("reason")), FString(TEXT("Caf\u00E9")));
		TestEqual(TEXT("Response recognized"), Messages[1].Type, EMessageType::Response);
		TestEqual(TEXT("Response id"), Messages[1].Number, 42);
	}
	FQuestInputForwarderMessage Rejected;
	TestFalse(TEXT("Malformed JSON rejected"), DecodeMessage(Bytes("{"), Rejected));
	TestFalse(TEXT("Response without result rejected"), DecodeMessage(Bytes("{\"type\":\"response\",\"id\":1,\"ok\":true}"), Rejected));
	TArray<uint8> TooLong;
	TooLong.Init('x', MaxFrameBytes + 1);
	TestFalse(TEXT("Oversized frame rejected"), Framer.Append(TooLong, AddLine));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FQuestInputForwarderClientTest, "QuestInputForwarder.Client.FakePipeAndHeadsetOrdering", Flags)

bool FQuestInputForwarderClientTest::RunTest(const FString& Parameters)
{
	ADD_LATENT_AUTOMATION_COMMAND(FExerciseControlPipe(*this));
	return true;
}

#endif
