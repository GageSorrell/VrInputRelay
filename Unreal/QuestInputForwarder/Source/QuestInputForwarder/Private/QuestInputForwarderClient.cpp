/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Private/QuestInputForwarderClient
 *
 * @file      QuestInputForwarderClient.cpp
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#include "QuestInputForwarderClient.h"

#if QUEST_INPUT_FORWARDER_ENABLED

#include "Async/Async.h"
#include "Containers/Queue.h"
#include "Dom/JsonObject.h"
#include "HAL/PlatformProcess.h"
#include "HAL/Runnable.h"
#include "HAL/RunnableThread.h"
#include "Misc/Paths.h"
#include "QuestInputForwarderModule.h"
#include "QuestInputForwarderProtocol.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"

#define LOCTEXT_NAMESPACE "QuestInputForwarderClient"

namespace
{
	constexpr double LaunchTimeout = 10;
	constexpr double RequestTimeout = 5;
	constexpr double HelloTimeout = 2;

	FString Field(const FJsonObject& Object, const TCHAR* Name)
	{
		FString Value;
		Object.TryGetStringField(Name, Value);
		return Value;
	}

	class FWindowsHandle
	{
	public:
		explicit FWindowsHandle(HANDLE InHandle) : Handle(InHandle) {}
		~FWindowsHandle()
		{
			if (IsValid())
			{
				::CloseHandle(Handle);
			}
		}
		FWindowsHandle(const FWindowsHandle&) = delete;
		FWindowsHandle& operator=(const FWindowsHandle&) = delete;

		bool IsValid() const { return Handle && Handle != INVALID_HANDLE_VALUE; }
		HANDLE Get() const { return Handle; }

	private:
		HANDLE Handle;
	};

	void CancelOperation(HANDLE Pipe, OVERLAPPED& Operation)
	{
		::CancelIoEx(Pipe, &Operation);
		DWORD Transferred = 0;
		::GetOverlappedResult(Pipe, &Operation, &Transferred, TRUE);
	}

	FString LaunchApp(FString Path)
	{
		if (Path.IsEmpty())
		{
			TCHAR Value[32768];
			DWORD Size = sizeof(Value);
			if (::RegGetValueW(HKEY_CURRENT_USER, TEXT("Software\\QuestInputForwarder"), TEXT("ExecutablePath"),
				RRF_RT_REG_SZ, nullptr, Value, &Size) == ERROR_SUCCESS)
			{
				Path = Value;
			}
		}
		if (Path.IsEmpty() || FPaths::IsRelative(Path) || !FPaths::FileExists(Path))
		{
			return LOCTEXT("AppPathMissing", "Quest Input Forwarder could not be found. Start the app or set its executable path in Editor Preferences.").ToString();
		}
		const FString Directory = FPaths::GetPath(Path);
		FProcHandle Process = FPlatformProcess::CreateProc(*Path, TEXT("--background"), true, false, false,
			nullptr, 0, *Directory, nullptr);
		if (!Process.IsValid())
		{
			return LOCTEXT("AppLaunchFailed", "Windows could not launch Quest Input Forwarder.").ToString();
		}
		FPlatformProcess::CloseProc(Process);
		return {};
	}
}

class FQuestInputForwarderPipe : public FRunnable
{
public:
	FQuestInputForwarderPipe(TWeakPtr<FQuestInputForwarderClient> InClient, FString InPipeName)
		: Client(MoveTemp(InClient)), PipeName(MoveTemp(InPipeName)),
		  StopEvent(::CreateEventW(nullptr, TRUE, FALSE, nullptr)),
		  WakeEvent(::CreateEventW(nullptr, FALSE, FALSE, nullptr))
	{
	}

	bool IsValid() const { return StopEvent.IsValid() && WakeEvent.IsValid(); }

	void Send(uint64 Generation, double Deadline, TArray<uint8> Bytes)
	{
		Writes.Enqueue({Generation, Deadline, MoveTemp(Bytes)});
		::SetEvent(WakeEvent.Get());
	}

	void Ensure(FString Path, double Deadline)
	{
		Launches.Enqueue({MoveTemp(Path), Deadline});
		::SetEvent(WakeEvent.Get());
	}

	virtual void Stop() override { ::SetEvent(StopEvent.Get()); }

	virtual uint32 Run() override
	{
		DWORD BackoffMs = 100;
		uint64 Generation = 0;
		PostConnection(EQuestInputForwarderConnection::Connecting, Generation);
		while (!IsStopping())
		{
			bool bAnswered = false;
			const FWindowsHandle Pipe(::CreateFileW(*PipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
				FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
			if (Pipe.IsValid())
			{
				PostConnection(EQuestInputForwarderConnection::Connecting, ++Generation);
				if (ReadConnection(Pipe.Get(), Generation, bAnswered))
				{
					BackoffMs = 100;
				}
			}
			PostConnection(EQuestInputForwarderConnection::Disconnected, Generation);
			if (IsStopping())
			{
				break;
			}
			FLaunch Launch;
			if (!bAnswered && Launches.Dequeue(Launch) && FPlatformTime::Seconds() < Launch.Deadline)
			{
				FString Error = LaunchApp(MoveTemp(Launch.Path));
				if (!Error.IsEmpty())
				{
					Post([Deadline = Launch.Deadline, Error = MoveTemp(Error)](FQuestInputForwarderClient& Target)
					{
						if (Target.LaunchDeadline == Deadline)
						{
							Target.FinishLaunch(Error);
						}
					});
				}
				BackoffMs = 100;
			}
			const HANDLE Events[] = {StopEvent.Get(), WakeEvent.Get()};
			::WaitForMultipleObjects(UE_ARRAY_COUNT(Events), Events, FALSE, BackoffMs);
			BackoffMs = FMath::Min<DWORD>(BackoffMs * 2, 1000);
		}
		return 0;
	}

private:
	struct FWrite
	{
		uint64 Generation;
		double Deadline;
		TArray<uint8> Bytes;
	};

	struct FLaunch
	{
		FString Path;
		double Deadline;
	};

	template <typename F>
	void Post(F&& Callback)
	{
		AsyncTask(ENamedThreads::GameThread, [Weak = Client, Callback = Forward<F>(Callback)]() mutable
		{
			if (const TSharedPtr<FQuestInputForwarderClient> Target = Weak.Pin(); Target && !Target->bStopped)
			{
				Callback(*Target);
			}
		});
	}

	void PostConnection(EQuestInputForwarderConnection Connection, uint64 Generation)
	{
		if (LastConnection != Connection)
		{
			LastConnection = Connection;
			Post([Connection, Generation](FQuestInputForwarderClient& Target) { Target.SetConnection(Connection, Generation); });
		}
	}

	bool IsStopping() const { return ::WaitForSingleObject(StopEvent.Get(), 0) == WAIT_OBJECT_0; }

	bool WriteQueued(HANDLE Pipe, uint64 Generation, HANDLE Event)
	{
		FWrite Entry;
		while (Writes.Dequeue(Entry))
		{
			if (Entry.Generation != Generation || FPlatformTime::Seconds() >= Entry.Deadline)
			{
				continue;
			}
			::ResetEvent(Event);
			OVERLAPPED Write{};
			Write.hEvent = Event;
			DWORD Count = 0;
			if (!::WriteFile(Pipe, Entry.Bytes.GetData(), Entry.Bytes.Num(), &Count, &Write))
			{
				if (::GetLastError() != ERROR_IO_PENDING)
				{
					return false;
				}
				const HANDLE Events[] = {StopEvent.Get(), Event};
				if (::WaitForMultipleObjects(UE_ARRAY_COUNT(Events), Events, FALSE, 2000) != WAIT_OBJECT_0 + 1)
				{
					CancelOperation(Pipe, Write);
					return false;
				}
				if (!::GetOverlappedResult(Pipe, &Write, &Count, FALSE))
				{
					return false;
				}
			}
			if (Count != static_cast<DWORD>(Entry.Bytes.Num()))
			{
				return false;
			}
		}
		return true;
	}

	bool ReadConnection(HANDLE Pipe, uint64 Generation, bool& bAnswered)
	{
		const FWindowsHandle ReadEvent(::CreateEventW(nullptr, TRUE, FALSE, nullptr));
		const FWindowsHandle WriteEvent(::CreateEventW(nullptr, TRUE, FALSE, nullptr));
		if (!ReadEvent.IsValid() || !WriteEvent.IsValid())
		{
			return false;
		}
		const HANDLE Events[] = {StopEvent.Get(), ReadEvent.Get(), WakeEvent.Get()};
		const double Deadline = FPlatformTime::Seconds() + HelloTimeout;
		QuestInputForwarderProtocol::FFramer Framer;
		uint8 Buffer[8192];
		OVERLAPPED Read{};
		Read.hEvent = ReadEvent.Get();
		bool bReading = false;
		bool bReady = false;
		bool bProtocolMismatch = false;
		while (!IsStopping() && !bProtocolMismatch)
		{
			if (bReady)
			{
				FLaunch Launch;
				while (Launches.Dequeue(Launch)) {}
				if (!WriteQueued(Pipe, Generation, WriteEvent.Get()))
				{
					break;
				}
			}
			else if (FPlatformTime::Seconds() >= Deadline)
			{
				break;
			}

			DWORD Count = 0;
			if (!bReading)
			{
				::ResetEvent(Read.hEvent);
				if (!::ReadFile(Pipe, Buffer, sizeof(Buffer), &Count, &Read))
				{
					if (::GetLastError() != ERROR_IO_PENDING)
					{
						break;
					}
					bReading = true;
				}
			}
			if (bReading)
			{
				const DWORD Wait = ::WaitForMultipleObjects(UE_ARRAY_COUNT(Events), Events, FALSE, bReady ? INFINITE : 100);
				if (Wait == WAIT_FAILED)
				{
					break;
				}
				if (Wait != WAIT_OBJECT_0 + 1)
				{
					continue;
				}
				bReading = false;
				if (!::GetOverlappedResult(Pipe, &Read, &Count, FALSE))
				{
					break;
				}
			}

			if (Count == 0 || !Framer.Append(MakeArrayView(Buffer, Count),
				[&](TArrayView<const uint8> Line)
				{
					FQuestInputForwarderMessage Message;
					if (bProtocolMismatch || !QuestInputForwarderProtocol::DecodeMessage(Line, Message))
					{
						return;
					}
					if (!bReady)
					{
						bAnswered = true;
						bProtocolMismatch = Message.Type != FQuestInputForwarderMessage::EType::Hello ||
							Message.Number != QuestInputForwarderProtocol::Version;
						if (bProtocolMismatch)
						{
							FLaunch Launch;
							while (Launches.Dequeue(Launch)) {}
							Post([](FQuestInputForwarderClient& Target)
							{
								const FString Error = LOCTEXT("UnsupportedProtocol", "Quest Input Forwarder uses an incompatible control protocol.").ToString();
								if (Target.LaunchDeadline > 0)
								{
									Target.FinishLaunch(Error);
								}
								else if (!Target.bReportedProtocolMismatch)
								{
									Target.ReportFailure(Error);
								}
								Target.bReportedProtocolMismatch = true;
							});
							return;
						}
						bReady = true;
						PostConnection(EQuestInputForwarderConnection::Connected, Generation);
						return;
					}
					Post([Generation, Message = MoveTemp(Message)](FQuestInputForwarderClient& Target) mutable
					{
						Target.Receive(Generation, MoveTemp(Message));
					});
				}))
			{
				break;
			}
		}
		if (bReading)
		{
			CancelOperation(Pipe, Read);
		}
		return bReady;
	}

	TWeakPtr<FQuestInputForwarderClient> Client;
	FString PipeName;
	FWindowsHandle StopEvent;
	FWindowsHandle WakeEvent;
	TQueue<FWrite, EQueueMode::Spsc> Writes;
	TQueue<FLaunch, EQueueMode::Spsc> Launches;
	TOptional<EQuestInputForwarderConnection> LastConnection;
};

#include "Windows/HideWindowsPlatformTypes.h"

FQuestInputForwarderClient::FQuestInputForwarderClient(FString InPipeName) : PipeName(MoveTemp(InPipeName))
{
}

FQuestInputForwarderClient::~FQuestInputForwarderClient()
{
	Shutdown();
}

void FQuestInputForwarderClient::Observe()
{
	check(IsInGameThread());
	if (bStopped || Thread)
	{
		return;
	}
	Pipe = MakeUnique<FQuestInputForwarderPipe>(AsShared(), PipeName);
	if (Pipe->IsValid())
	{
		Thread.Reset(FRunnableThread::Create(Pipe.Get(), TEXT("QuestInputForwarderControl")));
	}
	if (!Thread)
	{
		Pipe.Reset();
		ReportFailure(LOCTEXT("ThreadFailed", "Could not start the Quest Input Forwarder connection.").ToString());
		return;
	}
	Status.Connection = EQuestInputForwarderConnection::Connecting;
	Ticker = FTSTicker::GetCoreTicker().AddTicker(
		FTickerDelegate::CreateSP(AsShared(), &FQuestInputForwarderClient::Tick), 0.25f);
	OnStatusChanged.Broadcast();
}

void FQuestInputForwarderClient::EnsureApp(const FString& AppPathOverride)
{
	Observe();
	if (!Pipe || LaunchDeadline > 0 || Status.Connection == EQuestInputForwarderConnection::Connected)
	{
		return;
	}
	LaunchDeadline = FPlatformTime::Seconds() + LaunchTimeout;
	Pipe->Ensure(AppPathOverride, LaunchDeadline);
	Status.Connection = EQuestInputForwarderConnection::Connecting;
	OnStatusChanged.Broadcast();
}

void FQuestInputForwarderClient::FinishLaunch(const FString& Error)
{
	if (LaunchDeadline == 0)
	{
		return;
	}
	LaunchDeadline = 0;
	if (!Error.IsEmpty())
	{
		Status.Connection = EQuestInputForwarderConnection::Disconnected;
		OnStatusChanged.Broadcast();
		ReportFailure(Error);
	}
}

void FQuestInputForwarderClient::SetConnection(EQuestInputForwarderConnection Connection, uint64 NewGeneration)
{
	Generation = NewGeneration;
	if (Connection == EQuestInputForwarderConnection::Connected)
	{
		bReportedProtocolMismatch = false;
		Status.Connection = Connection;
		FinishLaunch({});
		RequestStatus();
	}
	else if (Connection == EQuestInputForwarderConnection::Disconnected)
	{
		Status = {};
		bRefreshing = false;
		bRefreshAgain = false;
		Status.Connection = LaunchDeadline > 0 ? EQuestInputForwarderConnection::Connecting : Connection;
		FailPending(LOCTEXT("PipeDisconnected", "Quest Input Forwarder disconnected.").ToString());
	}
	else
	{
		Status.Connection = Connection;
	}
	OnStatusChanged.Broadcast();
}

TFuture<FQuestInputForwarderReply> FQuestInputForwarderClient::Request(const FString& Command, const FString& DeviceId)
{
	return Send(Command, DeviceId);
}

TFuture<FQuestInputForwarderReply> FQuestInputForwarderClient::Send(const FString& Command, const FString& DeviceId,
	TUniqueFunction<void(const FQuestInputForwarderReply&)> OnReply)
{
	check(IsInGameThread());
	FPendingRequest Entry;
	TFuture<FQuestInputForwarderReply> Future = Entry.Promise.GetFuture();
	FString Error;
	if (Status.Connection != EQuestInputForwarderConnection::Connected || !Pipe)
	{
		Error = LOCTEXT("NotConnected", "Quest Input Forwarder is not connected.").ToString();
	}
	else if (Command != TEXT("status") && Command != TEXT("devices.list") && Command != TEXT("session.start") &&
		Command != TEXT("session.stop") && !(Command == TEXT("device.select") && !DeviceId.IsEmpty()))
	{
		Error = LOCTEXT("InvalidRequest", "Invalid Quest Input Forwarder request.").ToString();
	}

	if (!Error.IsEmpty())
	{
		const FQuestInputForwarderReply Reply{false, MoveTemp(Error), nullptr};
		Entry.Promise.SetValue(Reply);
		if (OnReply)
		{
			OnReply(Reply);
		}
		return Future;
	}

	do
	{
		NextId = NextId == MAX_int32 ? 1 : NextId + 1;
	}
	while (Pending.Contains(NextId));
	Entry.OnReply = MoveTemp(OnReply);
	const double Deadline = FPlatformTime::Seconds() + RequestTimeout;
	Entry.Deadline = Deadline;
	Pending.Add(NextId, MoveTemp(Entry));
	Pipe->Send(Generation, Deadline, QuestInputForwarderProtocol::EncodeRequest(NextId, Command, DeviceId));
	return Future;
}

void FQuestInputForwarderClient::Receive(uint64 MessageGeneration, FQuestInputForwarderMessage Message)
{
	if (Generation != MessageGeneration || Status.Connection != EQuestInputForwarderConnection::Connected)
	{
		return;
	}
	if (Message.Type == FQuestInputForwarderMessage::EType::State)
	{
		++StateRevision;
		UpdateState(*Message.Object);
		OnStatusChanged.Broadcast();
		RefreshHeadsets();
	}
	else if (Message.Type == FQuestInputForwarderMessage::EType::Response)
	{
		FPendingRequest Entry;
		if (!Pending.RemoveAndCopyValue(Message.Number, Entry))
		{
			return;
		}
		FQuestInputForwarderReply Reply;
		Reply.bOk = Message.bOk;
		if (Reply.bOk)
		{
			Reply.Result = Message.Object->GetObjectField(TEXT("result"));
		}
		else
		{
			Reply.Error = Field(*Message.Object->GetObjectField(TEXT("error")), TEXT("message"));
			if (Reply.Error.IsEmpty())
			{
				Reply.Error = LOCTEXT("RequestFailed", "Quest Input Forwarder rejected the request.").ToString();
			}
		}
		Entry.Promise.SetValue(Reply);
		if (Entry.OnReply)
		{
			Entry.OnReply(Reply);
		}
	}
}

void FQuestInputForwarderClient::UpdateState(const FJsonObject& Object)
{
	Status.bHasState = true;
	Status.bSessionActive = Field(Object, TEXT("session")) == TEXT("active");
	Status.SelectedDeviceId = Field(Object, TEXT("selectedDeviceId"));
	Status.Advertising = Field(Object, TEXT("advertising"));
	Status.Origin = Field(Object, TEXT("origin"));
	Status.Reason = Field(Object, TEXT("reason"));
	Object.TryGetBoolField(TEXT("discoverable"), Status.bDiscoverable);
	OrderHeadsets();
}

void FQuestInputForwarderClient::UpdateHeadsets(const FJsonObject& Object)
{
	const TArray<TSharedPtr<FJsonValue>>* Devices = nullptr;
	if (!Object.TryGetArrayField(TEXT("devices"), Devices))
	{
		return;
	}
	Status.Headsets.Reset();
	for (const TSharedPtr<FJsonValue>& Value : *Devices)
	{
		const TSharedPtr<FJsonObject>* Device = nullptr;
		if (Value->TryGetObject(Device) && (*Device).IsValid())
		{
			FQuestInputForwarderHeadsetInfo Headset;
			Headset.Id = Field(**Device, TEXT("id"));
			Headset.Name = Field(**Device, TEXT("name"));
			Headset.Readiness = Field(**Device, TEXT("readiness"));
			(*Device)->TryGetBoolField(TEXT("paired"), Headset.bPaired);
			(*Device)->TryGetBoolField(TEXT("connected"), Headset.bConnected);
			if (!Headset.Id.IsEmpty())
			{
				Status.Headsets.Add(MoveTemp(Headset));
			}
		}
	}
	Status.bHasHeadsets = true;
	OrderHeadsets();
}

void FQuestInputForwarderClient::OrderHeadsets()
{
	for (FQuestInputForwarderHeadsetInfo& Headset : Status.Headsets)
	{
		Headset.bSelected = Headset.Id == Status.SelectedDeviceId;
	}
	Status.Headsets.StableSort([](const FQuestInputForwarderHeadsetInfo& A, const FQuestInputForwarderHeadsetInfo& B)
	{
		return A.bSelected && !B.bSelected;
	});
}

void FQuestInputForwarderClient::RequestStatus()
{
	Send(TEXT("status"), {}, [this, Revision = StateRevision](const FQuestInputForwarderReply& Reply)
	{
		if (Reply.bOk)
		{
			// A state event received during the request is newer than the initial snapshot.
			if (Revision == StateRevision)
			{
				UpdateState(*Reply.Result);
				UpdateHeadsets(*Reply.Result);
			}
			OnStatusChanged.Broadcast();
			if (!Status.bHasHeadsets && !bRefreshing)
			{
				RefreshHeadsets();
			}
		}
		else if (Status.Connection == EQuestInputForwarderConnection::Connected)
		{
			ReportFailure(Reply.Error);
		}
	});
}

void FQuestInputForwarderClient::RefreshHeadsets()
{
	check(IsInGameThread());
	if (Status.Connection != EQuestInputForwarderConnection::Connected)
	{
		return;
	}
	if (bRefreshing)
	{
		bRefreshAgain = true;
		return;
	}
	bRefreshing = true;
	Send(TEXT("devices.list"), {}, [this](const FQuestInputForwarderReply& Reply)
	{
		bRefreshing = false;
		if (Reply.bOk)
		{
			UpdateHeadsets(*Reply.Result);
			OnStatusChanged.Broadcast();
		}
		else if (Status.Connection == EQuestInputForwarderConnection::Connected)
		{
			ReportFailure(Reply.Error);
		}
		if (bRefreshAgain)
		{
			bRefreshAgain = false;
			RefreshHeadsets();
		}
	});
}

void FQuestInputForwarderClient::SelectHeadset(const FString& DeviceId)
{
	check(IsInGameThread());
	if (!Status.bHasState || Status.bSessionActive)
	{
		return;
	}
	Send(TEXT("device.select"), DeviceId, [this](const FQuestInputForwarderReply& Reply)
	{
		if (!Reply.bOk && !bStopped)
		{
			ReportFailure(Reply.Error);
		}
	});
}

void FQuestInputForwarderClient::ReportFailure(const FString& Error)
{
	UE_LOG(LogQuestInputForwarder, Warning, TEXT("%s"), *Error);
	OnFailure.Broadcast(Error);
}

bool FQuestInputForwarderClient::Tick(float DeltaTime)
{
	const double Now = FPlatformTime::Seconds();
	if (LaunchDeadline > 0 && Now >= LaunchDeadline)
	{
		FinishLaunch(LOCTEXT("AppLaunchTimeout", "Quest Input Forwarder did not answer its control pipe.").ToString());
	}
	TArray<int32> Expired;
	for (const auto& Pair : Pending)
	{
		if (Now >= Pair.Value.Deadline)
		{
			Expired.Add(Pair.Key);
		}
	}
	for (int32 Id : Expired)
	{
		FPendingRequest Entry;
		if (Pending.RemoveAndCopyValue(Id, Entry))
		{
			const FQuestInputForwarderReply Reply{false, LOCTEXT("RequestTimeout", "Quest Input Forwarder did not answer the request.").ToString(), nullptr};
			Entry.Promise.SetValue(Reply);
			if (Entry.OnReply)
			{
				Entry.OnReply(Reply);
			}
		}
	}
	return !bStopped;
}

void FQuestInputForwarderClient::FailPending(const FString& Error)
{
	TMap<int32, FPendingRequest> Failed = MoveTemp(Pending);
	const FQuestInputForwarderReply Reply{false, Error, nullptr};
	for (auto& Pair : Failed)
	{
		Pair.Value.Promise.SetValue(Reply);
		if (Pair.Value.OnReply && !bStopped)
		{
			Pair.Value.OnReply(Reply);
		}
	}
}

void FQuestInputForwarderClient::Shutdown()
{
	check(IsInGameThread());
	if (bStopped)
	{
		return;
	}
	bStopped = true;
	FTSTicker::RemoveTicker(Ticker);
	if (Thread)
	{
		Pipe->Stop();
		Thread->WaitForCompletion();
		Thread.Reset();
		Pipe.Reset();
	}
	Status = {};
	FailPending(LOCTEXT("ClientStopped", "The Quest Input Forwarder client stopped.").ToString());
}

#undef LOCTEXT_NAMESPACE

#endif
