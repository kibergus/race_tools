// Copyright 2026 Alexey Guseynov. All Rights Reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// ==============================================================================

#pragma once

#include <vector>
#include <deque>
#include <string>
#include <chrono>
#include <memory>
#include <variant>
#include <thread>
#include <atomic>
#include <fstream>
#include <mutex>
#include <optional>
#include <windows.h>
#include <winhttp.h>
#include "logger.h"
#include "safe_queue.h"
#include "brt1_protocol.h"

struct BrotliEncoderStateStruct;

namespace race_tools {

// Tracks retry attempts within a sliding time window (windowDuration) and enforces
// exponential delay: 2^n seconds (clamped to maxAttempts, up to 16-30s).
class RetryBackoff {
public:
  explicit RetryBackoff(std::chrono::seconds windowDuration = std::chrono::minutes(5), int maxAttempts = 6);

  bool CanAttempt(std::chrono::steady_clock::time_point now);
  void RecordAttempt(std::chrono::steady_clock::time_point now);
  void Reset();

private:
  std::deque<std::chrono::steady_clock::time_point> attempts_;
  std::chrono::seconds windowDuration_;
  int maxAttempts_;
  void CleanOldAttempts(std::chrono::steady_clock::time_point now);
};

// Abstract base class representing a telemetry destination (sink).
class Sink {
public:
  using SessionMetadata = Brt1SessionMetadata;

  // Signals that a telemetry logging session has started.
  struct StartSession {
    std::chrono::system_clock::time_point sessionStartTime;
    std::string participantTag = "";
    SessionMetadata metadata = {};
  };

  // A chunk of metadata or CSV telemetry to be written to the sink.
  struct Line {
    std::string text;
    bool is_header = false;
    std::vector<double> values = {};
  };

  // Signals that the telemetry logging session has ended.
  struct EndSession {};

  using Message = std::variant<StartSession, Line, EndSession>;

  virtual void operator()(const StartSession& start) = 0;
  virtual void operator()(const Line& line) = 0;
  virtual void operator()(const EndSession& end) = 0;

  virtual void Abort() {}

  virtual std::optional<std::chrono::milliseconds> GetFlushTimeout() const { return std::nullopt; }
  virtual void OnFlushTimeout() {}

  virtual ~Sink() = default;
};

class FileSink : public Sink {
public:
  FileSink(const std::wstring& logDirectory, Logger& logger);
  virtual ~FileSink() override;

  virtual void operator()(const StartSession& start) override;
  virtual void operator()(const Line& line) override;
  virtual void operator()(const EndSession& end) override;

private:
  std::wstring logDirectory_;
  Logger& logger_;
  std::wstring filePath_;
  std::ofstream file_;

  Brt1StreamEncoder encoder_;
  ::BrotliEncoderStateStruct* brotliState_ = nullptr;
  size_t samplesSinceFlush_ = 0;

  void CompressAndWrite(const void* data, size_t size, int op);
  void FlushBrotli();
  void Close();
};

struct HttpSinkOptions {
  std::chrono::seconds bufferDuration = std::chrono::minutes(30);
  std::chrono::seconds backoffWindow = std::chrono::minutes(10);
  int maxBackoffAttempts = 8;
  std::chrono::seconds maxConnectionDuration = std::chrono::seconds(60);
  int maxEndSessionRetries = 10;
  std::optional<std::chrono::milliseconds> flushInterval = std::nullopt;
};

class HttpSink : public Sink {
public:
  static constexpr std::chrono::milliseconds kDefaultRemoteFlushInterval{50};
  static constexpr std::chrono::milliseconds kDefaultLocalhostFlushInterval{10};

  HttpSink(const std::string& serverAddress,
           const std::string& apiKey,
           Logger& logger,
           std::atomic<int>& activeUploads,
           const HttpSinkOptions& options = HttpSinkOptions());

  // Backward-compatible constructor overload
  HttpSink(const std::string& serverAddress,
           const std::string& apiKey,
           Logger& logger,
           std::atomic<int>& activeUploads,
           std::chrono::seconds bufferDuration,
           std::chrono::seconds backoffWindow,
           int maxBackoffAttempts,
           std::chrono::seconds maxConnectionDuration,
           int maxEndSessionRetries,
           std::optional<std::chrono::milliseconds> flushInterval = std::nullopt);

  std::chrono::milliseconds GetFlushInterval() const { return flushInterval_; }

  virtual ~HttpSink() override;

  virtual void operator()(const StartSession& start) override;
  virtual void operator()(const Line& line) override;
  virtual void operator()(const EndSession& end) override;

  virtual void Abort() override;

  virtual std::optional<std::chrono::milliseconds> GetFlushTimeout() const override;
  virtual void OnFlushTimeout() override;

private:
  std::string serverAddress_;
  std::string apiKey_;
  Logger& logger_;
  std::atomic<int>& activeUploads_;
  std::chrono::system_clock::time_point sessionStartTime_;

  // WinHTTP handle tracking with mutex protection for thread-safe Abort
  std::mutex handleMutex_;
  HINTERNET hSession_ = nullptr;
  HINTERNET hConnect_ = nullptr;
  HINTERNET hRequest_ = nullptr;
  bool connected_ = false;
  std::atomic<bool> aborted_{false};

  // BRT1 stream encoder & metadata
  Brt1StreamEncoder encoder_;
  Brt1SessionMetadata metadata_;
  ::BrotliEncoderStateStruct* brotliState_ = nullptr;
  std::string pendingCompressed_;
  std::chrono::milliseconds flushInterval_;
  bool hasUnflushedData_ = false;
  std::chrono::steady_clock::time_point firstUnflushedTime_{};

  // Telemetry buffer for reconnect/retry
  struct BufferedSample {
    std::chrono::steady_clock::time_point timestamp;
    std::vector<double> values;
  };
  std::deque<BufferedSample> buffer_;
  std::chrono::seconds bufferDuration_;

  // Reconnection tracking
  RetryBackoff backoff_;
  std::chrono::steady_clock::time_point lastConnectTime_;
  std::chrono::seconds maxConnectionDuration_;
  int maxEndSessionRetries_;

  // Helpers
  bool Connect();
  void Disconnect();
  void CompressAndSend(const void* data, size_t size, int op);
  void FlushBrotli();
  void WriteChunk(const std::string& data);
  void WriteFinalChunk();
  bool Finalize();
};

struct UploadTargetInfo {
  std::string serverAddress;
  std::string apiKey;
  int maxRetries = 5;
  int bufferDurationMinutes = 10;
};

// Lightweight command sink that signals session lifecycle and metadata to a local AUX app
// (e.g., Spiker:bit) via HTTP POST without sending full telemetry lines.
class CommandSink : public Sink {
public:
  CommandSink(const std::string& auxAddress,
              const std::string& uploadServerAddress,
              const std::string& uploadApiKey,
              Logger& logger,
              std::chrono::milliseconds heartbeatInterval = std::chrono::milliseconds(3000));
  CommandSink(const std::string& auxAddress,
              std::vector<UploadTargetInfo> uploadTargets,
              Logger& logger,
              std::chrono::milliseconds heartbeatInterval = std::chrono::milliseconds(3000));
  virtual ~CommandSink() override;

  virtual void operator()(const StartSession& start) override;
  virtual void operator()(const Line& line) override;
  virtual void operator()(const EndSession& end) override;

  virtual void Abort() override;

  static std::string BuildPayloadJson(const std::string& state,
                                      std::chrono::system_clock::time_point sessionStartTime,
                                      const std::string& participantTag,
                                      const Brt1SessionMetadata& metadata,
                                      const std::string& uploadServerAddress,
                                      const std::string& uploadApiKey);

  static std::string BuildPayloadJson(const std::string& state,
                                      std::chrono::system_clock::time_point sessionStartTime,
                                      const std::string& participantTag,
                                      const Brt1SessionMetadata& metadata,
                                      const std::vector<UploadTargetInfo>& uploadTargets);

private:
  std::string auxAddress_;
  std::vector<UploadTargetInfo> uploadTargets_;
  Logger& logger_;
  std::chrono::milliseconds heartbeatInterval_;

  std::chrono::system_clock::time_point sessionStartTime_;
  std::string participantTag_;
  Brt1SessionMetadata metadata_;
  std::chrono::steady_clock::time_point lastHeartbeatTime_;
  bool sessionActive_ = false;
  std::atomic<bool> aborted_{false};

  std::mutex handleMutex_;
  HINTERNET hSession_ = nullptr;

  bool SendCommand(const std::string& endpoint, const std::string& state);
};

// Runs a background thread that pops telemetry messages from a queue reader and
// dispatches them to a specific Sink implementation with an exception boundary.
class SinkWorker {
public:
  SinkWorker(std::unique_ptr<Sink> sink, SafeQueue<Sink::Message>::Reader reader);
  ~SinkWorker();

  SinkWorker(const SinkWorker&) = delete;
  SinkWorker& operator=(const SinkWorker&) = delete;
  SinkWorker(SinkWorker&&) = delete;
  SinkWorker& operator=(SinkWorker&&) = delete;

  void Abort();

private:
  std::unique_ptr<Sink> sink_;
  SafeQueue<Sink::Message>::Reader reader_;
  std::atomic<bool> active_{true};
  std::thread thread_;
  void WorkerThread();
};

} // namespace race_tools
