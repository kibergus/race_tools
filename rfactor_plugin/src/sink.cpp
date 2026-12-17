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

#include "sink.h"
#include <cmath>
#include <iomanip>
#include <chrono>
#include <sstream>
#include <filesystem>
#include <cctype>
#include <stdexcept>

#include <windows.h>
#include "net_utils.h"
#include <winhttp.h>
#include <brotli/encode.h>
#include "thirdparty/nlohmann/json.hpp"
#pragma comment(lib, "winhttp.lib")

namespace race_tools {

// -------------------------------------------------------------
// RetryBackoff Implementation
// -------------------------------------------------------------

RetryBackoff::RetryBackoff(std::chrono::seconds windowDuration, int maxAttempts)
    : windowDuration_(windowDuration), maxAttempts_(maxAttempts) {}

bool RetryBackoff::CanAttempt(std::chrono::steady_clock::time_point now) {
  CleanOldAttempts(now);
  if (attempts_.empty()) {
    return true;
  }
  size_t n = attempts_.size();
  if (n > static_cast<size_t>(maxAttempts_)) {
    n = maxAttempts_;
  }
  // 2 to the power of n
  auto backoffDuration = std::chrono::seconds(1 << n);
  return (now - attempts_.back()) >= backoffDuration;
}

void RetryBackoff::RecordAttempt(std::chrono::steady_clock::time_point now) {
  CleanOldAttempts(now);
  attempts_.push_back(now);
}

void RetryBackoff::Reset() {
  attempts_.clear();
}

void RetryBackoff::CleanOldAttempts(std::chrono::steady_clock::time_point now) {
  while (!attempts_.empty() && (now - attempts_.front()) > windowDuration_) {
    attempts_.erase(attempts_.begin());
  }
}

namespace {

struct WinHttpHandle {
  HINTERNET handle = nullptr;
  WinHttpHandle(HINTERNET h = nullptr) : handle(h) {}
  ~WinHttpHandle() {
    if (handle)
      WinHttpCloseHandle(handle);
  }
  HINTERNET get() const { return handle; }
  void reset(HINTERNET h = nullptr) {
    if (handle)
      WinHttpCloseHandle(handle);
    handle = h;
  }
  operator HINTERNET() const { return handle; }
};

void UploadBufferWinHttp(const std::string& data, const std::string& serverAddress,
                                const std::string& apiKey) {
  ServerAddressInfo addrInfo = ParseServerAddress(serverAddress);

  WinHttpHandle hSession = WinHttpOpen(L"BrBrDbTelemetry/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                                       WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (!hSession) {
    throw std::runtime_error("WinHttpOpen failed (error code " + std::to_string(GetLastError()) + ")");
  }

  WinHttpSetTimeouts(hSession, 10000, 10000, 30000, 30000);

  WinHttpHandle hConnect = WinHttpConnect(hSession, addrInfo.host.c_str(), addrInfo.port, 0);
  if (!hConnect) {
    throw std::runtime_error("WinHttpConnect failed (error code " + std::to_string(GetLastError()) + ")");
  }

  DWORD flags = addrInfo.useHttps ? WINHTTP_FLAG_SECURE : 0;
  WinHttpHandle hRequest = WinHttpOpenRequest(hConnect, L"POST", L"/api/upload/stream", NULL, WINHTTP_NO_REFERER,
                                              WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
  if (!hRequest) {
    throw std::runtime_error("WinHttpOpenRequest failed (error code " + std::to_string(GetLastError()) + ")");
  }

  // Add headers
  std::wstring headers = L"Content-Type: text/csv\r\n";
  if (!apiKey.empty()) {
    std::wstring wApiKey(apiKey.begin(), apiKey.end());
    headers += L"X-API-Key: " + wApiKey + L"\r\n";
  }

  WinHttpAddRequestHeaders(hRequest, headers.c_str(), (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE);

  // Send Request with data size
  bool sent =
      WinHttpSendRequest(hRequest, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, (DWORD)data.size(), 0);
  if (!sent) {
    throw std::runtime_error("WinHttpSendRequest failed (error code " + std::to_string(GetLastError()) + ")");
  }

  // Write data in chunks
  DWORD bytesWritten = 0;
  size_t offset = 0;
  while (offset < data.size()) {
    size_t chunkSize = (std::min)(data.size() - offset, size_t(16384));
    if (!WinHttpWriteData(hRequest, data.data() + offset, (DWORD)chunkSize, &bytesWritten)) {
      throw std::runtime_error("WinHttpWriteData failed (error code " + std::to_string(GetLastError()) + ")");
    }
    offset += chunkSize;
  }

  if (!WinHttpReceiveResponse(hRequest, NULL)) {
    throw std::runtime_error("WinHttpReceiveResponse failed (error code " + std::to_string(GetLastError()) + ")");
  }

  DWORD statusCode = 0;
  DWORD statusCodeSize = sizeof(statusCode);
  if (!WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                           WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusCodeSize, WINHTTP_NO_HEADER_INDEX)) {
    throw std::runtime_error("Failed to query HTTP status code (error code " + std::to_string(GetLastError()) + ")");
  }

  if (statusCode != 200) {
    std::string responseBody;
    DWORD bytesAvailable = 0;
    if (WinHttpQueryDataAvailable(hRequest, &bytesAvailable) && bytesAvailable > 0) {
      std::vector<char> respBuf(bytesAvailable + 1, 0);
      DWORD bytesRead = 0;
      if (WinHttpReadData(hRequest, respBuf.data(), bytesAvailable, &bytesRead)) {
        responseBody = std::string(respBuf.data(), bytesRead);
      }
    }
    std::string err = "Server returned status code " + std::to_string(statusCode);
    if (!responseBody.empty()) {
      err += " - Response: " + responseBody;
    }
    throw std::runtime_error(err);
  }
}

std::string WStringToString(const std::wstring& wstr) {
  std::string str;
  str.reserve(wstr.length());
  for (wchar_t wc : wstr) {
    str.push_back(static_cast<char>(wc));
  }
  return str;
}

} // namespace

// -------------------------------------------------------------
// Sinks Implementation
// -------------------------------------------------------------

FileSink::FileSink(const std::wstring& logDirectory, Logger& logger)
    : logDirectory_(logDirectory), logger_(logger) {}

FileSink::~FileSink() {
  Close();
}

void FileSink::operator()(const StartSession& start) {
  Close();

  auto time_t_val = std::chrono::system_clock::to_time_t(start.sessionStartTime);
  std::stringstream ss;
  if (start.participantTag.empty()) {
    ss << "BrBrDbTelemetry_" << time_t_val << "_server.brt1.br";
  } else {
    ss << "BrBrDbTelemetry_" << time_t_val << "_" << start.participantTag << "_server.brt1.br";
  }
  filePath_ = logDirectory_ + L"\\" + std::filesystem::path(ss.str()).wstring();

  file_.open(filePath_, std::ios::out | std::ios::binary | std::ios::trunc);
  if (!file_.is_open()) {
    logger_.Write("FileSink - Failed to open file: " + WStringToString(filePath_));
    return;
  }
  logger_.Write("FileSink - Started session, writing to: " + WStringToString(filePath_));

  encoder_.SetChannels(GetBrt1Channels(start.collectCameraOrientation));
  samplesSinceFlush_ = 0;

  if (brotliState_) {
    BrotliEncoderDestroyInstance(brotliState_);
  }
  brotliState_ = BrotliEncoderCreateInstance(nullptr, nullptr, nullptr);
  if (brotliState_) {
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_QUALITY, 4);
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_LGWIN, 22);
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_MODE, BROTLI_MODE_GENERIC);
  }

  // Stream initial BRT1 Magic and Metadata JSON chunks
  std::string magic = encoder_.EncodeMagicChunk();
  CompressAndWrite(magic.data(), magic.size(), BROTLI_OPERATION_PROCESS);
  std::string meta = encoder_.EncodeMetadataChunk(start.metadata);
  CompressAndWrite(meta.data(), meta.size(), BROTLI_OPERATION_PROCESS);
  FlushBrotli();
}

void FileSink::operator()(const Line& line) {
  if (line.is_header || line.values.empty() || !brotliState_ || !file_.is_open()) {
    return;
  }

  std::string chunk = encoder_.EncodeSample(line.values);
  CompressAndWrite(chunk.data(), chunk.size(), BROTLI_OPERATION_PROCESS);

  if (++samplesSinceFlush_ >= 200) { // Flush every ~2 seconds at 100 Hz
    FlushBrotli();
    samplesSinceFlush_ = 0;
  }
}

void FileSink::operator()(const EndSession& end) {
  (void)end;
  Close();
}

void FileSink::Close() {
  if (brotliState_) {
    std::string eos = encoder_.EncodeEOSChunk();
    CompressAndWrite(eos.data(), eos.size(), BROTLI_OPERATION_PROCESS);
    CompressAndWrite(nullptr, 0, BROTLI_OPERATION_FINISH);
    BrotliEncoderDestroyInstance(brotliState_);
    brotliState_ = nullptr;
  }
  if (file_.is_open()) {
    file_.flush();
    file_.close();
    logger_.Write("FileSink - Ended session, file closed: " + WStringToString(filePath_));
  }
}

void FileSink::CompressAndWrite(const void* data, size_t size, int op) {
  if (!brotliState_ || !file_.is_open()) return;

  const uint8_t* next_in = static_cast<const uint8_t*>(data);
  size_t available_in = size;
  BrotliEncoderOperation brotliOp = static_cast<BrotliEncoderOperation>(op);

  while (available_in > 0 || brotliOp != BROTLI_OPERATION_PROCESS || BrotliEncoderHasMoreOutput(brotliState_)) {
    uint8_t outBuf[8192];
    uint8_t* next_out = outBuf;
    size_t available_out = sizeof(outBuf);

    BROTLI_BOOL result = BrotliEncoderCompressStream(
        brotliState_,
        brotliOp,
        &available_in,
        &next_in,
        &available_out,
        &next_out,
        nullptr);

    size_t bytesProduced = sizeof(outBuf) - available_out;
    if (bytesProduced > 0) {
      file_.write(reinterpret_cast<const char*>(outBuf), bytesProduced);
    }

    if (!result) {
      logger_.Write("FileSink - Brotli compression error");
      break;
    }

    if (available_in == 0 && !BrotliEncoderHasMoreOutput(brotliState_)) {
      break;
    }
  }
}

void FileSink::FlushBrotli() {
  CompressAndWrite(nullptr, 0, BROTLI_OPERATION_FLUSH);
  if (file_.is_open()) {
    file_.flush();
  }
}

HttpSink::HttpSink(const std::string& serverAddress, const std::string& apiKey, Logger& logger, std::atomic<int>& activeUploads,
                   std::chrono::seconds bufferDuration, std::chrono::seconds backoffWindow, int maxBackoffAttempts,
                   std::chrono::seconds maxConnectionDuration, int maxEndSessionRetries,
                   std::optional<std::chrono::milliseconds> flushInterval)
    : serverAddress_(serverAddress), apiKey_(apiKey), logger_(logger), activeUploads_(activeUploads),
      flushInterval_(flushInterval.value_or(
          IsLocalhostAddress(serverAddress) ? kDefaultLocalhostFlushInterval : kDefaultRemoteFlushInterval)),
      bufferDuration_(bufferDuration),
      backoff_(backoffWindow, maxBackoffAttempts),
      maxConnectionDuration_(maxConnectionDuration), maxEndSessionRetries_(maxEndSessionRetries) {}

HttpSink::~HttpSink() {
  Disconnect();
}

void HttpSink::Abort() {
  HINTERNET hReq = hRequest_;
  if (hReq) {
    WinHttpCloseHandle(hReq);
  }
}

void HttpSink::operator()(const StartSession& start) {
  sessionStartTime_ = start.sessionStartTime;
  metadata_ = start.metadata;
  encoder_.SetChannels(GetBrt1Channels(start.collectCameraOrientation));
  buffer_.clear();
  backoff_.Reset();
  Disconnect();
  logger_.Write("HttpSink - Started session" +
                (start.participantTag.empty() ? "" : " for " + start.participantTag) +
                " using server " + serverAddress_);
}

void HttpSink::operator()(const Line& line) {
  if (line.is_header) {
    // Header information is transmitted in BRT1 via Chunk 0x02 (Metadata JSON) on Connect().
    return;
  }
  if (line.values.empty()) {
    return;
  }

  auto now = std::chrono::steady_clock::now();

  if (connected_) {
    if (now - lastConnectTime_ >= maxConnectionDuration_) {
      logger_.Write("HttpSink - Proactively rolling over connection (active for " +
                    std::to_string(std::chrono::duration_cast<std::chrono::seconds>(now - lastConnectTime_).count()) + "s)");
      if (Finalize()) {
        // Successful rollover acknowledged: data sent up to this point does not need to be replayed!
        buffer_.clear();
      }
    }
  }

  buffer_.push_back({now, line.values});
  while (!buffer_.empty() && (now - buffer_.front().timestamp) > bufferDuration_) {
    buffer_.pop_front();
  }

  if (!connected_) {
    if (backoff_.CanAttempt(now)) {
      backoff_.RecordAttempt(now);
      logger_.Write("HttpSink - Attempting to connect/reconnect to " + serverAddress_ + "...");
      if (Connect()) {
        try {
          encoder_.ResetDeltaState();
          if (buffer_.size() > 1) {
            for (size_t i = 0; i < buffer_.size() - 1; ++i) {
              std::string chunk = encoder_.EncodeSample(buffer_[i].values);
              CompressAndSend(chunk.data(), chunk.size(), BROTLI_OPERATION_PROCESS);
            }
            FlushBrotli();
          }
          backoff_.Reset(); // Reset backoff since connection and data write succeeded
        } catch (const std::exception& e) {
          logger_.Write(std::string("HttpSink - Failed to write buffer after reconnect: ") + e.what());
          Disconnect();
          return;
        }
      }
    }
  }

  if (connected_) {
    try {
      auto sampleNow = std::chrono::steady_clock::now();
      std::string chunk = encoder_.EncodeSample(line.values);
      CompressAndSend(chunk.data(), chunk.size(), BROTLI_OPERATION_PROCESS);
      if (!hasUnflushedData_) {
        hasUnflushedData_ = true;
        firstUnflushedTime_ = sampleNow;
      }
      if (flushInterval_ <= std::chrono::milliseconds(0) ||
          (sampleNow - firstUnflushedTime_) >= flushInterval_) {
        FlushBrotli();
      }
    } catch (const std::exception& e) {
      logger_.Write(std::string("HttpSink - Write error: ") + e.what());
      Disconnect();
    }
  }
}

std::optional<std::chrono::milliseconds> HttpSink::GetFlushTimeout() const {
  if (!connected_ || !hasUnflushedData_) {
    return std::nullopt;
  }
  auto elapsed = std::chrono::steady_clock::now() - firstUnflushedTime_;
  auto remaining = flushInterval_ - std::chrono::duration_cast<std::chrono::milliseconds>(elapsed);
  if (remaining.count() <= 0) {
    return std::chrono::milliseconds(0);
  }
  return remaining;
}

void HttpSink::OnFlushTimeout() {
  if (!connected_ || !hasUnflushedData_) {
    return;
  }
  try {
    FlushBrotli();
  } catch (const std::exception& e) {
    logger_.Write(std::string("HttpSink - Flush error: ") + e.what());
    Disconnect();
  }
}

bool HttpSink::Finalize() {
  if (!connected_) return false;

  bool success = false;
  try {
    std::string eos = encoder_.EncodeEOSChunk();
    CompressAndSend(eos.data(), eos.size(), BROTLI_OPERATION_PROCESS);
    CompressAndSend(nullptr, 0, BROTLI_OPERATION_FINISH);
    hasUnflushedData_ = false;
    WriteFinalChunk();

    if (!WinHttpReceiveResponse(hRequest_, NULL)) {
      throw std::runtime_error("WinHttpReceiveResponse failed (error code " + std::to_string(GetLastError()) + ")");
    }

    DWORD statusCode = 0;
    DWORD statusCodeSize = sizeof(statusCode);
    if (!WinHttpQueryHeaders(hRequest_, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                             WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusCodeSize, WINHTTP_NO_HEADER_INDEX)) {
      throw std::runtime_error("Failed to query HTTP status code (error code " + std::to_string(GetLastError()) + ")");
    }

    if (statusCode != 200 && statusCode != 201 && statusCode != 204) {
      std::string responseBody;
      DWORD bytesAvailable = 0;
      if (WinHttpQueryDataAvailable(hRequest_, &bytesAvailable) && bytesAvailable > 0) {
        std::vector<char> respBuf(bytesAvailable + 1, 0);
        DWORD bytesRead = 0;
        if (WinHttpReadData(hRequest_, respBuf.data(), bytesAvailable, &bytesRead)) {
          responseBody = std::string(respBuf.data(), bytesRead);
        }
      }
      std::string err = "Server returned status code " + std::to_string(statusCode);
      if (!responseBody.empty()) {
        err += " - Response: " + responseBody;
      }
      throw std::runtime_error(err);
    }
    success = true;
  } catch (const std::exception& e) {
    logger_.Write("HttpSink - Streaming finalization failed: " + std::string(e.what()));
  }

  Disconnect();
  return success;
}

void HttpSink::operator()(const EndSession& end) {
  (void)end;
  logger_.Write("HttpSink - Session ended, finalizing stream to " + serverAddress_);

  bool finalized = false;
  if (connected_) {
    finalized = Finalize();
    if (finalized) {
      logger_.Write("HttpSink - Streaming finished successfully, session finalized.");
      return;
    } else {
      logger_.Write("HttpSink - Active stream finalization failed. Retrying full upload...");
    }
  } else {
    logger_.Write("HttpSink - Session ended while disconnected. Retrying upload of buffered data...");
  }

  // Retry upload of buffered telemetry
  int maxRetries = maxEndSessionRetries_;
  for (int attempt = 1; attempt <= maxRetries; ++attempt) {
    logger_.Write("HttpSink - Re-upload attempt " + std::to_string(attempt) + "/" +
                  std::to_string(maxRetries) + " to " + serverAddress_ + "...");

    Disconnect();

    if (Connect()) {
      try {
        encoder_.ResetDeltaState();
        for (const auto& buffered : buffer_) {
          std::string chunk = encoder_.EncodeSample(buffered.values);
          CompressAndSend(chunk.data(), chunk.size(), BROTLI_OPERATION_PROCESS);
        }
        if (Finalize()) {
          logger_.Write("HttpSink - Retried upload succeeded on attempt " +
                        std::to_string(attempt) + ", session finalized.");
          finalized = true;
          break;
        }
      } catch (const std::exception& e) {
        logger_.Write("HttpSink - Re-upload attempt " + std::to_string(attempt) + " failed: " + e.what());
      }
    }

    if (attempt < maxRetries) {
      int backoffSec = (std::min)(1 << attempt, 16);
      logger_.Write("HttpSink - Waiting " + std::to_string(backoffSec) + "s before retry...");
      std::this_thread::sleep_for(std::chrono::seconds(backoffSec));
    }
  }

  if (!finalized) {
    logger_.Write("HttpSink - Failed to upload session to " + serverAddress_ +
                  " after " + std::to_string(maxRetries) + " attempts. Session saved to local file.");
    Disconnect();
  }
}

bool HttpSink::Connect() {
  Disconnect(); // Ensure clean state before connecting

  try {
    ServerAddressInfo addrInfo = ParseServerAddress(serverAddress_);

    hSession_ = WinHttpOpen(L"BrBrDbTelemetry/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                            WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession_) {
      throw std::runtime_error("WinHttpOpen failed (error code " + std::to_string(GetLastError()) + ")");
    }

    WinHttpSetTimeouts(hSession_, 10000, 10000, 30000, 30000);

    hConnect_ = WinHttpConnect(hSession_, addrInfo.host.c_str(), addrInfo.port, 0);
    if (!hConnect_) {
      throw std::runtime_error("WinHttpConnect failed (error code " + std::to_string(GetLastError()) + ")");
    }

    DWORD flags = addrInfo.useHttps ? WINHTTP_FLAG_SECURE : 0;
    hRequest_ = WinHttpOpenRequest(hConnect_, L"POST", L"/api/upload/stream", NULL, WINHTTP_NO_REFERER,
                                   WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
    if (!hRequest_) {
      throw std::runtime_error("WinHttpOpenRequest failed (error code " + std::to_string(GetLastError()) + ")");
    }

    // Add headers for Transfer-Encoding: chunked (Brotli-compressed binary stream)
    std::wstring headers =
        L"Content-Type: application/octet-stream\r\n"
        L"Content-Encoding: br\r\n"
        L"Transfer-Encoding: chunked\r\n";
    if (!apiKey_.empty()) {
      std::wstring wApiKey(apiKey_.begin(), apiKey_.end());
      headers += L"X-API-Key: " + wApiKey + L"\r\n";
    }

    if (!WinHttpAddRequestHeaders(hRequest_, headers.c_str(), (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE)) {
      throw std::runtime_error("WinHttpAddRequestHeaders failed (error code " + std::to_string(GetLastError()) + ")");
    }

    // Send Request with WINHTTP_IGNORE_REQUEST_TOTAL_LENGTH
    bool sent = WinHttpSendRequest(hRequest_, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, WINHTTP_IGNORE_REQUEST_TOTAL_LENGTH, 0);
    if (!sent) {
      throw std::runtime_error("WinHttpSendRequest failed (error code " + std::to_string(GetLastError()) + ")");
    }

    connected_ = true;
    lastConnectTime_ = std::chrono::steady_clock::now();
    activeUploads_++;
    logger_.Write("HttpSink - Connected to " + serverAddress_);

    if (brotliState_) {
      BrotliEncoderDestroyInstance(brotliState_);
      brotliState_ = nullptr;
    }
    brotliState_ = BrotliEncoderCreateInstance(nullptr, nullptr, nullptr);
    if (!brotliState_) {
      throw std::runtime_error("BrotliEncoderCreateInstance failed");
    }
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_QUALITY, 4);
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_LGWIN, 22);
    BrotliEncoderSetParameter(brotliState_, BROTLI_PARAM_MODE, BROTLI_MODE_GENERIC);
    pendingCompressed_.clear();
    hasUnflushedData_ = false;

    // Stream initial BRT1 Magic and Metadata JSON chunks
    std::string magic = encoder_.EncodeMagicChunk();
    CompressAndSend(magic.data(), magic.size(), BROTLI_OPERATION_PROCESS);
    std::string meta = encoder_.EncodeMetadataChunk(metadata_);
    CompressAndSend(meta.data(), meta.size(), BROTLI_OPERATION_PROCESS);
    FlushBrotli();

    return true;
  } catch (const std::exception& e) {
    logger_.Write("HttpSink - Connection to " + serverAddress_ + " failed: " + e.what());
    Disconnect();
    return false;
  }
}

void HttpSink::Disconnect() {
  if (brotliState_) {
    BrotliEncoderDestroyInstance(brotliState_);
    brotliState_ = nullptr;
  }
  pendingCompressed_.clear();
  hasUnflushedData_ = false;

  if (hRequest_) {
    WinHttpCloseHandle(hRequest_);
    hRequest_ = nullptr;
  }
  if (hConnect_) {
    WinHttpCloseHandle(hConnect_);
    hConnect_ = nullptr;
  }
  if (hSession_) {
    WinHttpCloseHandle(hSession_);
    hSession_ = nullptr;
  }
  if (connected_) {
    connected_ = false;
    activeUploads_--;
  }
}

void HttpSink::CompressAndSend(const void* data, size_t size, int op) {
  if (!brotliState_) {
    throw std::runtime_error("HttpSink - Brotli encoder not initialized");
  }

  BrotliEncoderOperation brotliOp = static_cast<BrotliEncoderOperation>(op);
  if (size == 0 && brotliOp == BROTLI_OPERATION_PROCESS) {
    return;
  }

  const uint8_t* next_in = static_cast<const uint8_t*>(data);
  size_t available_in = size;

  bool firstIteration = true;
  while (firstIteration || available_in > 0 || BrotliEncoderHasMoreOutput(brotliState_) ||
         (brotliOp == BROTLI_OPERATION_FINISH && !BrotliEncoderIsFinished(brotliState_))) {
    firstIteration = false;
    uint8_t outBuf[8192];
    uint8_t* next_out = outBuf;
    size_t available_out = sizeof(outBuf);

    BROTLI_BOOL result = BrotliEncoderCompressStream(
        brotliState_,
        brotliOp,
        &available_in,
        &next_in,
        &available_out,
        &next_out,
        nullptr);

    if (!result) {
      throw std::runtime_error("HttpSink - Brotli compression error");
    }

    size_t bytesProduced = sizeof(outBuf) - available_out;
    if (bytesProduced > 0) {
      pendingCompressed_.append(reinterpret_cast<const char*>(outBuf), bytesProduced);
      if (pendingCompressed_.size() >= 16384) {
        WriteChunk(pendingCompressed_);
        pendingCompressed_.clear();
      }
    }

    bool done = (available_in == 0 && !BrotliEncoderHasMoreOutput(brotliState_));
    if (brotliOp == BROTLI_OPERATION_FINISH) {
      done = done && (BrotliEncoderIsFinished(brotliState_) == BROTLI_TRUE);
    }
    if (done) {
      break;
    }
  }

  if (brotliOp != BROTLI_OPERATION_PROCESS && !pendingCompressed_.empty()) {
    WriteChunk(pendingCompressed_);
    pendingCompressed_.clear();
  }
}

void HttpSink::FlushBrotli() {
  CompressAndSend(nullptr, 0, BROTLI_OPERATION_FLUSH);
  hasUnflushedData_ = false;
}

void HttpSink::WriteChunk(const std::string& data) {
  if (data.empty()) return;
  std::stringstream ss;
  ss << std::hex << data.size() << "\r\n";
  std::string chunk = ss.str();
  chunk.append(data);
  chunk.append("\r\n");

  DWORD bytesWritten = 0;
  if (!WinHttpWriteData(hRequest_, chunk.data(), (DWORD)chunk.size(), &bytesWritten)) {
    throw std::runtime_error("WinHttpWriteData failed (error code " + std::to_string(GetLastError()) + ")");
  }
}

void HttpSink::WriteFinalChunk() {
  DWORD bytesWritten = 0;
  std::string chunk = "0\r\n\r\n";
  if (!WinHttpWriteData(hRequest_, chunk.data(), (DWORD)chunk.size(), &bytesWritten)) {
    throw std::runtime_error("WinHttpWriteData final chunk failed (error code " + std::to_string(GetLastError()) + ")");
  }
}

// -------------------------------------------------------------
// CommandSink Implementation
// -------------------------------------------------------------

CommandSink::CommandSink(const std::string& auxAddress,
                         const std::string& uploadServerAddress,
                         const std::string& uploadApiKey,
                         Logger& logger,
                         std::chrono::milliseconds heartbeatInterval)
    : auxAddress_(auxAddress.empty() ? "http://127.0.0.1:18920" : auxAddress),
      uploadTargets_{UploadTargetInfo{uploadServerAddress, uploadApiKey}},
      logger_(logger),
      heartbeatInterval_(heartbeatInterval) {}

CommandSink::CommandSink(const std::string& auxAddress,
                         std::vector<UploadTargetInfo> uploadTargets,
                         Logger& logger,
                         std::chrono::milliseconds heartbeatInterval)
    : auxAddress_(auxAddress.empty() ? "http://127.0.0.1:18920" : auxAddress),
      uploadTargets_(std::move(uploadTargets)),
      logger_(logger),
      heartbeatInterval_(heartbeatInterval) {}

CommandSink::~CommandSink() {
  Abort();
}

void CommandSink::Abort() {
  aborted_ = true;
  std::lock_guard<std::mutex> lock(handleMutex_);
  if (hSession_) {
    WinHttpCloseHandle(hSession_);
    hSession_ = nullptr;
  }
}

std::string CommandSink::BuildPayloadJson(const std::string& state,
                                          std::chrono::system_clock::time_point sessionStartTime,
                                          const std::string& participantTag,
                                          const Brt1SessionMetadata& metadata,
                                          const std::string& uploadServerAddress,
                                          const std::string& uploadApiKey) {
  std::vector<UploadTargetInfo> targets = {UploadTargetInfo{uploadServerAddress, uploadApiKey}};
  return BuildPayloadJson(state, sessionStartTime, participantTag, metadata, targets);
}

std::string CommandSink::BuildPayloadJson(const std::string& state,
                                          std::chrono::system_clock::time_point sessionStartTime,
                                          const std::string& participantTag,
                                          const Brt1SessionMetadata& metadata,
                                          const std::vector<UploadTargetInfo>& uploadTargets) {
  nlohmann::json payload;
  payload["state"] = state;
  auto startMs = std::chrono::duration_cast<std::chrono::milliseconds>(
      sessionStartTime.time_since_epoch()).count();
  payload["session_start_unix_ms"] = startMs;
  payload["participant_tag"] = participantTag;

  nlohmann::json metaObj = nlohmann::json::object();
  std::string resolvedTrack = metadata.trackName.empty() ? "Unknown Track" : metadata.trackName;
  std::string resolvedDriver = metadata.driverName.empty() ? "Unknown Driver" : metadata.driverName;
  std::string resolvedLeague = metadata.league.empty() ? "kartsim" : metadata.league;
  std::string resolvedClass = metadata.className.empty() ? "Unknown Class" : metadata.className;
  std::string resolvedSession = metadata.sessionName.empty() ? "Practice" : metadata.sessionName;

  metaObj["Track name"] = resolvedTrack;
  metaObj["Date"] = metadata.date;
  metaObj["Time"] = metadata.time;
  metaObj["Driver name"] = resolvedDriver;
  metaObj["League"] = resolvedLeague;
  metaObj["Class"] = resolvedClass;
  metaObj["Session"] = resolvedSession;

  if (!metadata.sessionId.empty()) {
    metaObj["Session ID"] = metadata.sessionId;
  }
  if (!metadata.kartNumber.empty()) {
    metaObj["kart_number"] = metadata.kartNumber;
  }
  if (!metadata.trackConfiguration.empty()) {
    metaObj["Track configuration"] = metadata.trackConfiguration;
  }
  if (metadata.cameraProjection.enabled) {
    const auto& cp = metadata.cameraProjection;
    metaObj["camera_projection"] = {
      {"vfov_deg", cp.vfovDeg},
      {"resolution_px", {cp.resolutionW, cp.resolutionH}}
    };
  }
  payload["metadata"] = metaObj;

  nlohmann::json targetObj = nlohmann::json::object();
  if (!uploadTargets.empty()) {
    targetObj["server_address"] = uploadTargets.front().serverAddress;
    targetObj["api_key"] = uploadTargets.front().apiKey;
  } else {
    targetObj["server_address"] = "";
    targetObj["api_key"] = "";
  }
  payload["upload_target"] = targetObj;

  nlohmann::json targetsArr = nlohmann::json::array();
  for (const auto& t : uploadTargets) {
    targetsArr.push_back({
      {"server_address", t.serverAddress},
      {"api_key", t.apiKey},
      {"max_retries", t.maxRetries},
      {"buffer_duration_minutes", t.bufferDurationMinutes}
    });
  }
  payload["upload_targets"] = targetsArr;

  return payload.dump();
}

void CommandSink::operator()(const StartSession& start) {
  sessionStartTime_ = start.sessionStartTime;
  participantTag_ = start.participantTag;
  metadata_ = start.metadata;
  sessionActive_ = true;
  aborted_ = false;
  lastHeartbeatTime_ = std::chrono::steady_clock::now();

  logger_.Write("CommandSink - Signalling session start to AUX app at " + auxAddress_);
  SendCommand("/api/session/heartbeat", "active");
}

void CommandSink::operator()(const Line& line) {
  if (aborted_ || !sessionActive_ || line.is_header) {
    return;
  }
  auto now = std::chrono::steady_clock::now();
  if ((now - lastHeartbeatTime_) >= heartbeatInterval_) {
    lastHeartbeatTime_ = now;
    SendCommand("/api/session/heartbeat", "active");
  }
}

void CommandSink::operator()(const EndSession& end) {
  (void)end;
  if (!sessionActive_) {
    return;
  }
  sessionActive_ = false;
  if (!aborted_) {
    logger_.Write("CommandSink - Signalling session stop to AUX app at " + auxAddress_);
    SendCommand("/api/session/stop", "stopped");
  }
}

bool CommandSink::SendCommand(const std::string& endpoint, const std::string& state) {
  if (aborted_) return false;

  ServerAddressInfo addrInfo;
  try {
    addrInfo = ParseServerAddress(auxAddress_);
  } catch (...) {
    return false;
  }
  if (addrInfo.host.empty()) {
    return false;
  }

  std::string body = BuildPayloadJson(
      state, sessionStartTime_, participantTag_, metadata_, uploadTargets_);

  HINTERNET hSession = nullptr;
  HINTERNET hConnect = nullptr;
  HINTERNET hRequest = nullptr;
  bool ok = false;

  try {
    hSession = WinHttpOpen(L"BrBrDbCommandSink/1.0", WINHTTP_ACCESS_TYPE_NO_PROXY,
                           WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) return false;

    {
      std::lock_guard<std::mutex> lock(handleMutex_);
      if (aborted_) {
        WinHttpCloseHandle(hSession);
        return false;
      }
      hSession_ = hSession;
    }

    WinHttpSetTimeouts(hSession, 500, 500, 500, 500);

    hConnect = WinHttpConnect(hSession, addrInfo.host.c_str(), addrInfo.port, 0);
    if (hConnect) {
      DWORD flags = addrInfo.useHttps ? WINHTTP_FLAG_SECURE : 0;
      std::wstring wEndpoint(endpoint.begin(), endpoint.end());
      hRequest = WinHttpOpenRequest(hConnect, L"POST", wEndpoint.c_str(), NULL,
                                    WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
      if (hRequest) {
        std::wstring headers = L"Content-Type: application/json\r\n";
        BOOL sent = WinHttpSendRequest(
            hRequest, headers.c_str(), static_cast<DWORD>(-1),
            const_cast<char*>(body.data()), static_cast<DWORD>(body.size()),
            static_cast<DWORD>(body.size()), 0);
        if (sent && WinHttpReceiveResponse(hRequest, NULL)) {
          DWORD statusCode = 0;
          DWORD statusCodeSize = sizeof(statusCode);
          if (WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                                  WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusCodeSize,
                                  WINHTTP_NO_HEADER_INDEX)) {
            ok = (statusCode >= 200 && statusCode < 300);
          }
        }
      }
    }
  } catch (...) {
    ok = false;
  }

  if (hRequest) WinHttpCloseHandle(hRequest);
  if (hConnect) WinHttpCloseHandle(hConnect);
  {
    std::lock_guard<std::mutex> lock(handleMutex_);
    if (hSession_) {
      WinHttpCloseHandle(hSession_);
      hSession_ = nullptr;
    }
  }

  return ok;
}

SinkWorker::SinkWorker(std::unique_ptr<Sink> sink, SafeQueue<Sink::Message>::Reader reader)
    : sink_(std::move(sink)), reader_(std::move(reader)), active_(true) {
  thread_ = std::thread(&SinkWorker::WorkerThread, this);
}

void SinkWorker::Abort() {
  active_ = false;
  if (sink_) {
    sink_->Abort();
  }
}

SinkWorker::~SinkWorker() {
  if (thread_.joinable()) {
    thread_.join();
  }
}

void SinkWorker::WorkerThread() {
  Sink::Message msg;
  while (active_) {
    auto flushTimeout = sink_ ? sink_->GetFlushTimeout() : std::nullopt;
    if (flushTimeout.has_value()) {
      auto status = reader_.PopFor(msg, *flushTimeout);
      if (status == SafeQueue<Sink::Message>::PopStatus::Shutdown) {
        break;
      }
      if (status == SafeQueue<Sink::Message>::PopStatus::Timeout) {
        if (active_ && sink_) {
          sink_->OnFlushTimeout();
        }
        continue;
      }
    } else {
      if (!reader_.Pop(msg)) {
        break;
      }
    }

    if (active_ && sink_) {
      std::visit(*sink_, msg);
    }
  }
}

} // namespace race_tools
