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

#define _CRT_SECURE_NO_WARNINGS
#include <winsock2.h>
#include <ws2tcpip.h>
#include "math_utils.h"
#include "net_utils.h"
#include "config.h"
#include "logger.h"
#include "sink.h"
#include "brbrdb_telemetry_plugin.h"
#include <brotli/decode.h>
#include <iostream>
#include <cassert>
#include <cmath>
#include <cctype>
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <cstring>
#include <thread>
#include <mutex>
#include <condition_variable>
#include <atomic>
#include <map>

using namespace race_tools;

// Helper to check closeness of doubles
bool IsClose(double a, double b, double epsilon = 1e-6) {
  return std::abs(a - b) < epsilon;
}

static std::string DecompressBrotliFile(const std::string& path) {
  std::ifstream f(path, std::ios::binary | std::ios::ate);
  if (!f.is_open()) return "";
  std::streamsize compressedSize = f.tellg();
  if (compressedSize <= 0) return "";
  f.seekg(0, std::ios::beg);
  std::vector<uint8_t> compressedData(compressedSize);
  f.read(reinterpret_cast<char*>(compressedData.data()), compressedSize);
  f.close();

  std::vector<uint8_t> decompressed(65536 * 4);
  size_t decodedSize = decompressed.size();
  BrotliDecoderResult decResult = BrotliDecoderDecompress(
      compressedData.size(), compressedData.data(), &decodedSize, decompressed.data());
  if (decResult != BROTLI_DECODER_RESULT_SUCCESS) return "";
  return std::string(reinterpret_cast<char*>(decompressed.data()), decodedSize);
}

void TestIdentityMatrix() {
  TelemVect3 ori[3];
  ori[0].Set(1.0, 0.0, 0.0);
  ori[1].Set(0.0, 1.0, 0.0);
  ori[2].Set(0.0, 0.0, 1.0);

  double qx = 0.0, qy = 0.0, qz = 0.0, qw = 0.0;
  MatrixToQuaternion(ori, qx, qy, qz, qw);

  // Identity rotation should correspond to quaternion [0, 0, 0, 1] (or [0, 0, 0, -1])
  assert(IsClose(qx, 0.0));
  assert(IsClose(qy, 0.0));
  assert(IsClose(qz, 0.0));
  assert(IsClose(std::abs(qw), 1.0));
  std::cout << "TestIdentityMatrix passed!" << std::endl;
}

void TestRotation90X() {
  // 90 degree rotation around X axis:
  // R = [ 1   0   0 ]
  //     [ 0   0  -1 ]
  //     [ 0   1   0 ]
  TelemVect3 ori[3];
  ori[0].Set(1.0, 0.0, 0.0);
  ori[1].Set(0.0, 0.0, -1.0);
  ori[2].Set(0.0, 1.0, 0.0);

  double qx = 0.0, qy = 0.0, qz = 0.0, qw = 0.0;
  MatrixToQuaternion(ori, qx, qy, qz, qw);

  // q = [sin(45), 0, 0, cos(45)] = [0.707107, 0, 0, 0.707107]
  assert(IsClose(std::abs(qx), 0.70710678));
  assert(IsClose(qy, 0.0));
  assert(IsClose(qz, 0.0));
  assert(IsClose(std::abs(qw), 0.70710678));
  std::cout << "TestRotation90X passed!" << std::endl;
}

void TestRotation90Y() {
  // 90 degree rotation around Y axis:
  // R = [  0  0  1 ]
  //     [  0  1  0 ]
  //     [ -1  0  0 ]
  TelemVect3 ori[3];
  ori[0].Set(0.0, 0.0, 1.0);
  ori[1].Set(0.0, 1.0, 0.0);
  ori[2].Set(-1.0, 0.0, 0.0);

  double qx = 0.0, qy = 0.0, qz = 0.0, qw = 0.0;
  MatrixToQuaternion(ori, qx, qy, qz, qw);

  // q = [0, sin(45), 0, cos(45)] = [0, 0.707107, 0, 0.707107]
  assert(IsClose(qx, 0.0));
  assert(IsClose(std::abs(qy), 0.70710678));
  assert(IsClose(qz, 0.0));
  assert(IsClose(std::abs(qw), 0.70710678));
  std::cout << "TestRotation90Y passed!" << std::endl;
}

void TestRotation90Z() {
  // 90 degree rotation around Z axis:
  // R = [ 0 -1  0 ]
  //     [ 1  0  0 ]
  //     [ 0  0  1 ]
  TelemVect3 ori[3];
  ori[0].Set(0.0, -1.0, 0.0);
  ori[1].Set(1.0, 0.0, 0.0);
  ori[2].Set(0.0, 0.0, 1.0);

  double qx = 0.0, qy = 0.0, qz = 0.0, qw = 0.0;
  MatrixToQuaternion(ori, qx, qy, qz, qw);

  // q = [0, 0, sin(45), cos(45)] = [0, 0, 0.707107, 0.707107]
  assert(IsClose(qx, 0.0));
  assert(IsClose(qy, 0.0));
  assert(IsClose(std::abs(qz), 0.70710678));
  assert(IsClose(std::abs(qw), 0.70710678));
  std::cout << "TestRotation90Z passed!" << std::endl;
}

void TestVehicleAndCameraNedFrdQuaternions() {
  constexpr double kPi = 3.14159265358979323846;
  auto deg2rad = [kPi](double d) { return d * kPi / 180.0; };
  auto require = [](bool cond, const char* msg) {
    if (!cond) {
      throw std::runtime_error(msg);
    }
  };

  // 1. Level facing Game North (+Z_rf) -> (0, 0, 0, 1)
  {
    TelemVect3 mOri[3];
    mOri[0].Set(-1.0, 0.0, 0.0);
    mOri[1].Set(0.0, 1.0, 0.0);
    mOri[2].Set(0.0, 0.0, -1.0);
    TelemVect3 mCamOri[3];
    mCamOri[0].Set(1.0, 0.0, 0.0);
    mCamOri[1].Set(0.0, 1.0, 0.0);
    mCamOri[2].Set(0.0, 0.0, 1.0);

    double vqx, vqy, vqz, vqw;
    double cqx, cqy, cqz, cqw;
    VehicleOriToNedQuaternion(mOri, vqx, vqy, vqz, vqw);
    CameraOriToNedQuaternion(mCamOri, cqx, cqy, cqz, cqw);

    require(IsClose(vqx, 0.0) && IsClose(vqy, 0.0) && IsClose(vqz, 0.0) && IsClose(vqw, 1.0), "Vehicle North");
    require(IsClose(cqx, 0.0) && IsClose(cqy, 0.0) && IsClose(cqz, 0.0) && IsClose(cqw, 1.0), "Camera North");
  }

  // 2. Level facing Game East (+X_rf, +90 deg CW yaw) -> (0, 0, +0.70710678, +0.70710678)
  {
    TelemVect3 mOri[3];
    mOri[0].Set(0.0, 0.0, -1.0);  // row 0: col0.x=0, col1.x=0, col2.x=-1
    mOri[1].Set(0.0, 1.0, 0.0);   // row 1: col0.y=0, col1.y=1, col2.y=0
    mOri[2].Set(1.0, 0.0, 0.0);   // row 2: col0.z=1, col1.z=0, col2.z=0
    TelemVect3 mCamOri[3];
    mCamOri[0].Set(0.0, 0.0, -1.0);
    mCamOri[1].Set(0.0, 1.0, 0.0);
    mCamOri[2].Set(1.0, 0.0, 0.0);

    double vqx, vqy, vqz, vqw;
    double cqx, cqy, cqz, cqw;
    VehicleOriToNedQuaternion(mOri, vqx, vqy, vqz, vqw);
    CameraOriToNedQuaternion(mCamOri, cqx, cqy, cqz, cqw);

    require(IsClose(vqx, 0.0) && IsClose(vqy, 0.0), "Vehicle East XY");
    require(IsClose(vqz, 0.70710678) && IsClose(vqw, 0.70710678), "Vehicle East ZW");
    require(IsClose(cqx, 0.0) && IsClose(cqy, 0.0), "Camera East XY");
    require(IsClose(cqz, 0.70710678) && IsClose(cqw, 0.70710678), "Camera East ZW");
  }

  // 3. Nose/camera pitched up +30 deg -> (0, +sin(15 deg), 0, cos(15 deg))
  {
    double a = deg2rad(30.0);
    double ca = std::cos(a), sa = std::sin(a);
    TelemVect3 mOri[3];
    mOri[0].Set(-1.0, 0.0, 0.0);
    mOri[1].Set(0.0, ca, -sa);
    mOri[2].Set(0.0, -sa, -ca);
    TelemVect3 mCamOri[3];
    mCamOri[0].Set(1.0, 0.0, 0.0);
    mCamOri[1].Set(0.0, ca, -sa);
    mCamOri[2].Set(0.0, sa, ca);

    double expectedY = std::sin(deg2rad(15.0));
    double expectedW = std::cos(deg2rad(15.0));
    double vqx, vqy, vqz, vqw;
    double cqx, cqy, cqz, cqw;
    VehicleOriToNedQuaternion(mOri, vqx, vqy, vqz, vqw);
    CameraOriToNedQuaternion(mCamOri, cqx, cqy, cqz, cqw);

    require(IsClose(vqx, 0.0) && IsClose(vqy, expectedY) && IsClose(vqz, 0.0) && IsClose(vqw, expectedW), "Vehicle Pitch");
    require(IsClose(cqx, 0.0) && IsClose(cqy, expectedY) && IsClose(cqz, 0.0) && IsClose(cqw, expectedW), "Camera Pitch");
  }

  // 4. Rolled right-side down +20 deg -> (+sin(10 deg), 0, 0, cos(10 deg))
  {
    double p = deg2rad(20.0);
    double cp = std::cos(p), sp = std::sin(p);
    TelemVect3 mOri[3];
    mOri[0].Set(-cp, sp, 0.0);
    mOri[1].Set(sp, cp, 0.0);
    mOri[2].Set(0.0, 0.0, -1.0);
    TelemVect3 mCamOri[3];
    mCamOri[0].Set(cp, -sp, 0.0);
    mCamOri[1].Set(sp, cp, 0.0);
    mCamOri[2].Set(0.0, 0.0, 1.0);

    double expectedX = std::sin(deg2rad(10.0));
    double expectedW = std::cos(deg2rad(10.0));
    double vqx, vqy, vqz, vqw;
    double cqx, cqy, cqz, cqw;
    VehicleOriToNedQuaternion(mOri, vqx, vqy, vqz, vqw);
    CameraOriToNedQuaternion(mCamOri, cqx, cqy, cqz, cqw);

    require(IsClose(vqx, expectedX) && IsClose(vqy, 0.0) && IsClose(vqz, 0.0) && IsClose(vqw, expectedW), "Vehicle Roll");
    require(IsClose(cqx, expectedX) && IsClose(cqy, 0.0) && IsClose(cqz, 0.0) && IsClose(cqw, expectedW), "Camera Roll");
  }

  // 5. Hemisphere continuity across 180 deg South
  {
    double y1 = deg2rad(175.0);
    double q1x = 0.0, q1y = 0.0, q1z = std::sin(y1 / 2.0), q1w = std::cos(y1 / 2.0);
    double y2 = deg2rad(-175.0);
    double q2x = 0.0, q2y = 0.0, q2z = std::sin(y2 / 2.0), q2w = std::cos(y2 / 2.0);
    AlignQuaternionHemisphere(q2x, q2y, q2z, q2w, q1x, q1y, q1z, q1w);
    double dot = q1x * q2x + q1y * q2y + q1z * q2z + q1w * q2w;
    require(dot > 0.0, "Hemisphere dot > 0");
    require(IsClose(q2z, std::sin(deg2rad(185.0) / 2.0)), "Hemisphere qz");
    require(IsClose(q2w, std::cos(deg2rad(185.0) / 2.0)), "Hemisphere qw");
  }

  std::cout << "TestVehicleAndCameraNedFrdQuaternions passed!" << std::endl;
}

void TestParseServerAddress() {
  {
    ServerAddressInfo info = ParseServerAddress("http://localhost");
    assert(info.host == L"localhost");
    assert(info.port == 80);
    assert(info.useHttps == false);
  }
  {
    ServerAddressInfo info = ParseServerAddress("https://127.0.0.1:8080");
    assert(info.host == L"127.0.0.1");
    assert(info.port == 8080);
    assert(info.useHttps == true);
  }
  {
    ServerAddressInfo info = ParseServerAddress("example.com:443");
    assert(info.host == L"example.com");
    assert(info.port == 443);
    assert(info.useHttps == false);
  }
  {
    ServerAddressInfo info = ParseServerAddress("localhost");
    assert(info.host == L"localhost");
    assert(info.port == 80);
    assert(info.useHttps == false);
  }
  std::cout << "TestParseServerAddress passed!" << std::endl;
}

void TestConfigLoadSave() {
  std::wstring tempConfigPath = L"test_temp_config.json";

  // Cleanup any left-over file
  std::error_code ec;
  std::filesystem::remove(tempConfigPath, ec);

  // 1. Test loading from a non-existent file.
  // It should throw an exception.
  bool threwOnMissing = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::exception&) {
    threwOnMissing = true;
  }
  assert(threwOnMissing);

  // 2. Test saving a customized configuration
  PluginConfig customConfig;
  assert(customConfig.allParticipantsInRace == false);
  assert(customConfig.collectCameraOrientation == false);
  customConfig.allParticipantsInRace = true;
  customConfig.collectCameraOrientation = true;
  customConfig.carNameRegexp = "IAME Cadet #.*";
  customConfig.league = "cadet_cup";
  customConfig.driverNameOverrides.push_back({"#8", "Alexey Guseynov"});
  customConfig.driverNameOverrides.push_back({"#9", "Second Driver"});

  SinkConfig sink1;
  sink1.type = "file";
  sink1.path = "c:/code/rfactor/telemetry_test";
  // sink1.enabled defaults to true
  customConfig.sinks.push_back(sink1);

  SinkConfig sink2;
  sink2.type = "http";
  sink2.serverAddress = "https://myracedb.com:8080";
  sink2.apiKey = "secret_api_key_123";
  sink2.enabled = false;
  customConfig.sinks.push_back(sink2);

  SinkConfig sink3;
  sink3.type = "command";
  sink3.serverAddress = "http://127.0.0.1:18920";
  sink3.enabled = true;
  customConfig.sinks.push_back(sink3);

  SavePluginConfig(tempConfigPath, customConfig);

  // 3. Test loading the customized configuration back
  PluginConfig loadedCustom = LoadPluginConfig(tempConfigPath);
  assert(loadedCustom.allParticipantsInRace == true);
  assert(loadedCustom.collectCameraOrientation == true);
  assert(loadedCustom.carNameRegexp == "IAME Cadet #.*");
  assert(loadedCustom.league == "cadet_cup");
  assert(loadedCustom.driverNameOverrides.size() == 2);
  assert(loadedCustom.driverNameOverrides[0].carNameRegexp == "#8");
  assert(loadedCustom.driverNameOverrides[0].driverName == "Alexey Guseynov");
  assert(loadedCustom.driverNameOverrides[1].carNameRegexp == "#9");
  assert(loadedCustom.driverNameOverrides[1].driverName == "Second Driver");
  assert(loadedCustom.sinks.size() == 3);
  assert(loadedCustom.sinks[0].type == "file");
  assert(loadedCustom.sinks[0].path == "c:/code/rfactor/telemetry_test");
  assert(loadedCustom.sinks[0].enabled == true);
  assert(loadedCustom.sinks[1].type == "http");
  assert(loadedCustom.sinks[1].serverAddress == "https://myracedb.com:8080");
  assert(loadedCustom.sinks[1].apiKey == "secret_api_key_123");
  assert(loadedCustom.sinks[1].enabled == false);
  assert(loadedCustom.sinks[1].maxRetries == 10);
  assert(loadedCustom.sinks[1].bufferDurationMinutes == 30);
  assert(loadedCustom.sinks[2].type == "command");
  assert(loadedCustom.sinks[2].serverAddress == "http://127.0.0.1:18920");
  assert(loadedCustom.sinks[2].enabled == true);

  // 4. Test loading malformed JSON.
  // Let's overwrite the file with bad JSON.
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"car_name_regexp\": \"unterminated_string ";
    badFile.close();
  }

  // LoadPluginConfig should throw an exception (nlohmann::json::parse_error)
  bool threwException = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::exception&) {
    threwException = true;
  }
  assert(threwException);

  // 5. Test loading invalid type inside driver_name_overrides
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"driver_name_overrides\": [ { \"car_name_regexp\": 123, \"driver_name\": \"Alexey\" } ] }";
    badFile.close();
  }
  bool threwOnBadOverrideType = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnBadOverrideType = true;
  }
  assert(threwOnBadOverrideType);

  // 6. Test loading missing driver_name in driver_name_overrides
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"driver_name_overrides\": [ { \"car_name_regexp\": \"#8\" } ] }";
    badFile.close();
  }
  bool threwOnMissingField = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnMissingField = true;
  }
  assert(threwOnMissingField);

  // 7. Test loading invalid sink type
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"sinks\": [ { \"type\": \"invalid_sink_type\" } ] }";
    badFile.close();
  }
  bool threwOnBadSinkType = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnBadSinkType = true;
  }
  assert(threwOnBadSinkType);

  // 8. Test loading http sink missing server_address
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"sinks\": [ { \"type\": \"http\", \"api_key\": \"123\" } ] }";
    badFile.close();
  }
  bool threwOnMissingServerAddress = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnMissingServerAddress = true;
  }
  assert(threwOnMissingServerAddress);

  // 9. Test loading all_participants_in_race with non-boolean
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"all_participants_in_race\": \"not_a_bool\" }";
    badFile.close();
  }
  bool threwOnBadAllParticipants = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnBadAllParticipants = true;
  }
  assert(threwOnBadAllParticipants);

  // 10. Test loading collect_camera_orientation with non-boolean
  {
    std::ofstream badFile(tempConfigPath);
    badFile << "{ \"collect_camera_orientation\": 123 }";
    badFile.close();
  }
  bool threwOnBadCollectCamera = false;
  try {
    LoadPluginConfig(tempConfigPath);
  } catch (const std::runtime_error&) {
    threwOnBadCollectCamera = true;
  }
  assert(threwOnBadCollectCamera);

  // Cleanup
  std::filesystem::remove(tempConfigPath, ec);

  std::cout << "TestConfigLoadSave passed!" << std::endl;
}

void TestLoggerCriticalError() {
  std::wstring tempLogPath = L"test_temp_logger.log";
  std::error_code ec;
  std::filesystem::remove(tempLogPath, ec);

  Logger logger;
  assert(logger.Open(tempLogPath));

  logger.SetTerminateOnCritical(false);
  logger.SetShowMessageBoxOnCritical(false);

  logger.LogCritical("This is a test critical error message");
  logger.Close();

  // Open the file and verify it has the logged critical error message
  std::ifstream logFile(tempLogPath);
  assert(logFile.is_open());
  std::string line;
  bool foundMessage = false;
  while (std::getline(logFile, line)) {
    if (line.find("CRITICAL ERROR: This is a test critical error message") != std::string::npos) {
      foundMessage = true;
      break;
    }
  }
  logFile.close();
  std::filesystem::remove(tempLogPath, ec);

  assert(foundMessage);
  std::cout << "TestLoggerCriticalError passed!" << std::endl;
}

void TestRetryBackoff() {
  // Test default 5-minute, 6-attempt 2^n backoff
  {
    RetryBackoff backoff;
    auto T0 = std::chrono::steady_clock::now();

    // 1. Initial attempt should be allowed
    assert(backoff.CanAttempt(T0));

    // 2. Record first attempt
    backoff.RecordAttempt(T0); // attempts: [T0]

    // 3. n=1 -> backoff is 2^1 = 2 seconds
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(1)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(2)));

    // 4. Record second attempt at T0 + 2s
    backoff.RecordAttempt(T0 + std::chrono::seconds(2)); // attempts: [T0, T0+2]

    // 5. n=2 -> backoff is 2^2 = 4 seconds since last attempt (T0+2) -> T0+6
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(5)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(6)));

    // 6. Record third attempt at T0 + 6s
    backoff.RecordAttempt(T0 + std::chrono::seconds(6)); // attempts: [T0, T0+2, T0+6]

    // 7. n=3 -> backoff is 2^3 = 8 seconds since T0+6 -> T0+14
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(13)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(14)));
    backoff.RecordAttempt(T0 + std::chrono::seconds(14)); // attempts: [T0, T0+2, T0+6, T0+14] (n=4)

    // 8. n=4 -> backoff is 2^4 = 16 seconds since T0+14 -> T0+30
    backoff.RecordAttempt(T0 + std::chrono::seconds(30)); // attempts: [T0, T0+2, T0+6, T0+14, T0+30] (n=5)

    // 9. n=5 -> backoff is 2^5 = 32 seconds since T0+30 -> T0+62
    backoff.RecordAttempt(T0 + std::chrono::seconds(62)); // attempts: [T0, T0+2, T0+6, T0+14, T0+30, T0+62] (n=6)

    // 10. n=6 -> backoff is 2^6 = 64 seconds since T0+62 -> T0+126
    backoff.RecordAttempt(T0 + std::chrono::seconds(126)); // attempts: [T0, T0+2, T0+6, T0+14, T0+30, T0+62, T0+126] (size=7)

    // 11. Capped at 6 attempts -> backoff is 64 seconds since T0+126 -> T0+190
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(189)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(190)));

    // 12. Test expiration (5 minutes / 300 seconds window)
    // Check after 300 seconds since T0+126, which is T0+426.
    // The oldest remaining attempt is T0, delta at T0+427 is 427s > 300s.
    // So all attempts should expire and clean up.
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(427)));

    // 13. Test Reset
    backoff.RecordAttempt(T0 + std::chrono::seconds(427));
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(428))); // n=1, backoff 2s
    backoff.Reset();
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(428))); // Reset cleared everything
  }

  // Test custom configuration (10s window, max 3 attempts)
  {
    RetryBackoff backoff(std::chrono::seconds(10), 3);
    auto T0 = std::chrono::steady_clock::now();

    assert(backoff.CanAttempt(T0));
    backoff.RecordAttempt(T0); // attempts: [T0] (n=1)

    // n=1 -> backoff is 2^1 = 2 seconds
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(1)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(2)));
    backoff.RecordAttempt(T0 + std::chrono::seconds(2)); // attempts: [T0, T0+2] (n=2)

    // n=2 -> backoff is 2^2 = 4 seconds -> T0+6
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(5)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(6)));
    backoff.RecordAttempt(T0 + std::chrono::seconds(6)); // attempts: [T0, T0+2, T0+6] (n=3)

    // n=3 (capped) -> backoff is 2^3 = 8 seconds -> T0+14
    assert(!backoff.CanAttempt(T0 + std::chrono::seconds(13)));
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(14)));

    // Test expiration with 10s window:
    // At T0+13, attempts older than 10 seconds (T0 and T0+2) expire.
    // Remaining attempt: [T0+6]. size = 1.
    // n=1 -> backoff is 2s since T0+6 -> T0+8.
    // Since T0+13 >= T0+8, it should be allowed!
    assert(backoff.CanAttempt(T0 + std::chrono::seconds(13)));
  }

  std::cout << "TestRetryBackoff passed!" << std::endl;
}

void TestSanitizeFilename() {
  assert(SanitizeFilename("John Doe") == "John_Doe");
  assert(SanitizeFilename("Driver #123") == "Driver_123");
  assert(SanitizeFilename("A/B\\C") == "A_B_C");
  assert(SanitizeFilename("Normal_Name-1") == "Normal_Name-1");
  assert(SanitizeFilename("...Special...") == "Special");
  assert(SanitizeFilename("") == "");
  std::cout << "TestSanitizeFilename passed!" << std::endl;
}

void TestMultiParticipantTelemetry() {
  std::wstring moduleDir = GetCurrentModuleDirectory();
  std::wstring configPath = GetConfigFilePath();
  std::wstring tempLogDir = moduleDir + L"\\test_multipart_logs";
  std::error_code ec;
  std::filesystem::remove_all(tempLogDir, ec);
  std::filesystem::create_directories(tempLogDir, ec);

  std::wstring backupConfigPath = configPath + L".bak";
  if (std::filesystem::exists(configPath)) {
    std::filesystem::copy_file(configPath, backupConfigPath, std::filesystem::copy_options::overwrite_existing, ec);
  }

  PluginConfig testConfig;
  testConfig.carNameRegexp = ".*";
  testConfig.allParticipantsInRace = true;
  testConfig.league = "test_league";
  SinkConfig fSink;
  fSink.type = "file";
  std::string tempLogDirA = std::filesystem::path(tempLogDir).string();
  fSink.path = tempLogDirA;
  fSink.enabled = true;
  testConfig.sinks.push_back(fSink);
  SavePluginConfig(configPath, testConfig);

  {
    BrBrDbTelemetryPlugin plugin(tempLogDir);
    plugin.Startup(7);
    assert(plugin.WantsTelemetryUpdates() == 2);

    ScoringInfoV01 scoring = {};
    std::strcpy(scoring.mTrackName, "Rowrah");
    scoring.mSession = 10; // Race
    scoring.mNumVehicles = 2;

    VehicleScoringInfoV01 vehicles[2] = {};
    vehicles[0].mID = 1;
    std::strcpy(vehicles[0].mDriverName, "PlayerDriver");
    std::strcpy(vehicles[0].mVehicleName, "Kart #1");
    std::strcpy(vehicles[0].mVehicleClass, "Senior MAX");
    vehicles[0].mIsPlayer = true;

    vehicles[1].mID = 2;
    std::strcpy(vehicles[1].mDriverName, "RivalDriver");
    std::strcpy(vehicles[1].mVehicleName, "Kart #2");
    std::strcpy(vehicles[1].mVehicleClass, "Senior MAX");
    vehicles[1].mIsPlayer = false;

    scoring.mVehicle = vehicles;

    plugin.EnterRealtime();
    plugin.UpdateScoring(scoring);

    TelemInfoV01 telem1 = {};
    telem1.mID = 1;
    telem1.mElapsedTime = 10.0;
    std::strcpy(telem1.mVehicleName, "Kart #1");
    std::strcpy(telem1.mTrackName, "Rowrah");
    plugin.UpdateTelemetry(telem1);

    TelemInfoV01 telem2 = {};
    telem2.mID = 2;
    telem2.mElapsedTime = 10.0;
    std::strcpy(telem2.mVehicleName, "Kart #2");
    std::strcpy(telem2.mTrackName, "Rowrah");
    plugin.UpdateTelemetry(telem2);

    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    plugin.ExitRealtime();
    plugin.Shutdown();

    int logCount = 0;
    bool foundPlayerFile = false;
    bool foundRivalFile = false;
    for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
      std::string filename = entry.path().filename().string();
      if (filename.find(".brt1.br") != std::string::npos) {
        logCount++;
        std::string decompressed = DecompressBrotliFile(entry.path().string());
        if (filename.find("PlayerDriver") != std::string::npos) {
          foundPlayerFile = true;
          assert(decompressed.find("PlayerDriver") != std::string::npos);
        }
        if (filename.find("RivalDriver") != std::string::npos) {
          foundRivalFile = true;
          assert(decompressed.find("RivalDriver") != std::string::npos);
        }
      }
    }
    assert(logCount == 2);
    assert(foundPlayerFile);
    assert(foundRivalFile);
  }

  if (std::filesystem::exists(backupConfigPath)) {
    std::filesystem::copy_file(backupConfigPath, configPath, std::filesystem::copy_options::overwrite_existing, ec);
    std::filesystem::remove(backupConfigPath, ec);
  }
  std::filesystem::remove_all(tempLogDir, ec);

  std::cout << "TestMultiParticipantTelemetry passed!" << std::endl;
}

void TestPlayerOnlyTelemetry() {
  std::wstring moduleDir = GetCurrentModuleDirectory();
  std::wstring configPath = GetConfigFilePath();
  std::wstring tempLogDir = moduleDir + L"\\test_playeronly_logs";
  std::error_code ec;
  std::filesystem::remove_all(tempLogDir, ec);
  std::filesystem::create_directories(tempLogDir, ec);

  std::wstring backupConfigPath = configPath + L".bak";
  if (std::filesystem::exists(configPath)) {
    std::filesystem::copy_file(configPath, backupConfigPath, std::filesystem::copy_options::overwrite_existing, ec);
  }

  PluginConfig testConfig;
  testConfig.carNameRegexp = ".*";
  testConfig.allParticipantsInRace = false;
  testConfig.league = "test_league";
  SinkConfig fSink;
  fSink.type = "file";
  std::string tempLogDirA = std::filesystem::path(tempLogDir).string();
  fSink.path = tempLogDirA;
  fSink.enabled = true;
  testConfig.sinks.push_back(fSink);
  SavePluginConfig(configPath, testConfig);

  {
    BrBrDbTelemetryPlugin plugin(tempLogDir);
    plugin.Startup(7);
    assert(plugin.WantsTelemetryUpdates() == 1);

    ScoringInfoV01 scoring = {};
    std::strcpy(scoring.mTrackName, "Rowrah");
    scoring.mSession = 10;
    scoring.mNumVehicles = 1;

    VehicleScoringInfoV01 vehicle = {};
    vehicle.mID = 1;
    std::strcpy(vehicle.mDriverName, "SoloDriver");
    std::strcpy(vehicle.mVehicleName, "Kart #1");
    std::strcpy(vehicle.mVehicleClass, "Senior MAX");
    vehicle.mIsPlayer = true;
    scoring.mVehicle = &vehicle;

    plugin.EnterRealtime();
    plugin.UpdateScoring(scoring);

    TelemInfoV01 telem = {};
    telem.mID = 1;
    telem.mElapsedTime = 5.0;
    std::strcpy(telem.mVehicleName, "Kart #1");
    std::strcpy(telem.mTrackName, "Rowrah");
    plugin.UpdateTelemetry(telem);

    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    plugin.ExitRealtime();
    plugin.Shutdown();

    int fileCount = 0;
    for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
      std::string filename = entry.path().filename().string();
      if (filename.find("_server.brt1.br") != std::string::npos) {
        fileCount++;
        assert(filename.find("SoloDriver") == std::string::npos);
      }
    }
    assert(fileCount == 1);
  }

  if (std::filesystem::exists(backupConfigPath)) {
    std::filesystem::copy_file(backupConfigPath, configPath, std::filesystem::copy_options::overwrite_existing, ec);
    std::filesystem::remove(backupConfigPath, ec);
  }
  std::filesystem::remove_all(tempLogDir, ec);

  std::cout << "TestPlayerOnlyTelemetry passed!" << std::endl;
}

class MockTestSink : public Sink {
public:
  std::vector<std::string>& lines_;
  bool& startReceived_;
  bool& endReceived_;

  MockTestSink(std::vector<std::string>& lines, bool& startReceived, bool& endReceived)
      : lines_(lines), startReceived_(startReceived), endReceived_(endReceived) {}

  void operator()(const StartSession& start) override {
    (void)start;
    startReceived_ = true;
  }
  void operator()(const Line& line) override {
    lines_.push_back(line.text);
  }
  void operator()(const EndSession& end) override {
    (void)end;
    endReceived_ = true;
  }
};

void TestSinkWorkerGracefulDrain() {
  SafeQueue<Sink::Message> queue;
  std::vector<std::string> lines;
  bool startReceived = false;
  bool endReceived = false;

  {
    auto mockSink = std::make_unique<MockTestSink>(lines, startReceived, endReceived);
    SinkWorker worker(std::move(mockSink), queue.reader());

    queue.Push(Sink::StartSession{});
    for (int i = 0; i < 50; ++i) {
      queue.Push(Sink::Line{"Line " + std::to_string(i)});
    }
    queue.Push(Sink::EndSession{});
    queue.SignalShutdown();
    // Destructor of SinkWorker runs when exiting this scope
  }

  // Verify that all messages were drained and processed before worker destruction completed
  if (!startReceived || lines.size() != 50 || lines[0] != "Line 0" ||
      lines[49] != "Line 49" || !endReceived) {
    throw std::runtime_error("TestSinkWorkerGracefulDrain assertions failed!");
  }

  std::cout << "TestSinkWorkerGracefulDrain passed!" << std::endl;
}

void TestBrt1FramingAndMagic() {
  Brt1StreamEncoder encoder;
  std::string magic = encoder.EncodeMagicChunk();
  assert(magic.size() == 7);
  // [0x04, 0x00, 0x01, 'B', 'R', 'T', '1']
  assert(static_cast<uint8_t>(magic[0]) == 0x04);
  assert(static_cast<uint8_t>(magic[1]) == 0x00);
  assert(static_cast<uint8_t>(magic[2]) == 0x01);
  assert(magic.substr(3, 4) == "BRT1");

  std::string eos = encoder.EncodeEOSChunk();
  assert(eos.size() == 3);
  assert(static_cast<uint8_t>(eos[0]) == 0x00);
  assert(static_cast<uint8_t>(eos[1]) == 0x00);
  assert(static_cast<uint8_t>(eos[2]) == 0xFF);

  std::cout << "TestBrt1FramingAndMagic passed!" << std::endl;
}

void TestBrt1StreamRoundTrip() {
  Brt1SessionMetadata meta;
  meta.trackName = "Rowrah";
  meta.date = "2026-05-10";
  meta.time = "14:30:00";
  meta.driverName = "Driver A";
  meta.league = "kartsim";
  meta.className = "cadet";
  meta.sessionName = "Practice";
  meta.kartNumber = "12";

  Brt1StreamEncoder encoder;
  Brt1StreamDecoder decoder;

  // 1. Send Magic
  std::string magic = encoder.EncodeMagicChunk();
  decoder.Feed(magic);
  std::unordered_map<std::string, double> record;
  std::string err;
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MagicReceived);

  // 2. Send Metadata
  std::string metaChunk = encoder.EncodeMetadataChunk(meta);
  assert(metaChunk.find("\"track_name\"") == std::string::npos);
  assert(metaChunk.find("\"driver_name\"") == std::string::npos);
  decoder.Feed(metaChunk);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MetadataReceived);
  assert(decoder.GetMetadata().trackName == "Rowrah");
  assert(decoder.GetMetadata().driverName == "Driver A");
  assert(decoder.GetMetadata().kartNumber == "12");
  assert(decoder.GetChannels().size() == 61);

  // 3. Send First Sample (Must be Baseline 0x03)
  std::vector<double> s1(61, 0.0);
  s1[0] = 1778423400.0; // Time
  s1[1] = 10.5;         // x
  s1[2] = 20.3;         // z
  s1[3] = 25.0;         // Speed
  s1[7] = 85.0;         // Throttle
  s1[8] = 0.0;          // Brake

  std::string c1 = encoder.EncodeSample(s1);
  assert(static_cast<uint8_t>(c1[2]) == static_cast<uint8_t>(Brt1ChunkType::Baseline));
  decoder.Feed(c1);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
  assert(IsClose(record["Time"], 1778423400.0, 1e-3));
  assert(IsClose(record["x"], 10.5, 1e-3));
  assert(IsClose(record["Speed"], 25.0, 1e-2));

  // 4. Send Second Sample (Small delta -> Delta 0x04)
  std::vector<double> s2 = s1;
  s2[0] += 0.010; // +10ms
  s2[1] += 0.25;  // +0.25m
  s2[3] += 0.5;   // +0.5 m/s

  std::string c2 = encoder.EncodeSample(s2);
  assert(static_cast<uint8_t>(c2[2]) == static_cast<uint8_t>(Brt1ChunkType::Delta));
  decoder.Feed(c2);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::SampleDecoded);
  assert(IsClose(record["Time"], 1778423400.010, 1e-3));
  assert(IsClose(record["x"], 10.75, 1e-3));
  assert(IsClose(record["Speed"], 25.5, 1e-2));

  // 5. Send EOS
  std::string eos = encoder.EncodeEOSChunk();
  decoder.Feed(eos);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::EndOfStream);

  std::cout << "TestBrt1StreamRoundTrip passed!" << std::endl;
}

void TestBrt1NaNAndKeyframeHandling() {
  Brt1StreamEncoder encoder(GetDefaultBrt1Channels(), /*maxSamplesBetweenKeyframes=*/10);
  Brt1StreamDecoder decoder;

  decoder.Feed(encoder.EncodeMagicChunk());
  std::unordered_map<std::string, double> record;
  std::string err;
  decoder.Step(record, err);

  Brt1SessionMetadata meta;
  meta.trackName = "Test";
  decoder.Feed(encoder.EncodeMetadataChunk(meta));
  decoder.Step(record, err);

  std::vector<double> s(61, 10.0);
  s[7] = std::numeric_limits<double>::quiet_NaN(); // Throttle is NaN

  std::string c1 = encoder.EncodeSample(s);
  assert(static_cast<uint8_t>(c1[2]) == static_cast<uint8_t>(Brt1ChunkType::Baseline));
  decoder.Feed(c1);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
  assert(std::isnan(record["Throttle"]));

  // Next sample: Throttle stays NaN -> should emit Delta with 0x8000
  s[0] += 0.01;
  std::string c2 = encoder.EncodeSample(s);
  assert(static_cast<uint8_t>(c2[2]) == static_cast<uint8_t>(Brt1ChunkType::Delta));
  decoder.Feed(c2);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::SampleDecoded);
  assert(std::isnan(record["Throttle"]));

  // Next sample: Throttle transitions from NaN to 50.0 -> MUST emit Baseline (Keyframe)!
  s[0] += 0.01;
  s[7] = 50.0;
  std::string c3 = encoder.EncodeSample(s);
  assert(static_cast<uint8_t>(c3[2]) == static_cast<uint8_t>(Brt1ChunkType::Baseline));
  decoder.Feed(c3);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
  assert(IsClose(record["Throttle"], 50.0, 1e-1));

  // Next: Test overflow delta (> 32767 * scale)
  // Steering Angle has scale 0.05. Max delta is 32767 * 0.05 = 1638 deg.
  // Jump steering by 2000 deg -> forces keyframe
  s[0] += 0.01;
  s[9] += 2000.0;
  std::string c4 = encoder.EncodeSample(s);
  assert(static_cast<uint8_t>(c4[2]) == static_cast<uint8_t>(Brt1ChunkType::Baseline));

  std::cout << "TestBrt1NaNAndKeyframeHandling passed!" << std::endl;
}

void TestFileSinkBrotliBrt1() {
  std::string tempLogDir = "test_filesink_brotli_dir";
  std::error_code ec;
  std::filesystem::remove_all(tempLogDir, ec);
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger;
  logger.Open(tempLogDir + "/test.log");
  std::wstring wLogDir(tempLogDir.begin(), tempLogDir.end());

  Sink::SessionMetadata meta;
  meta.trackName = "Silverstone";
  meta.driverName = "Alice";
  meta.date = "2026-11-05";
  meta.time = "22:00:00";

  auto now = std::chrono::system_clock::now();
  {
    FileSink sink(wLogDir, logger);
    sink(Sink::StartSession{now, "Car1", meta});

    std::vector<double> sample1(61, 0.0);
    sample1[0] = 1778423400.0; // Time
    sample1[1] = 10.0;          // x
    sample1[2] = 20.0;          // z
    sample1[3] = 30.0;          // Speed
    sink(Sink::Line{"", false, sample1});

    std::vector<double> sample2 = sample1;
    sample2[0] += 0.01;
    sample2[1] += 0.1;
    sink(Sink::Line{"", false, sample2});

    sink(Sink::EndSession{});
  }

  // Find generated .brt1.br file
  std::string generatedFile;
  for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
    if (entry.path().filename().string().find(".brt1.br") != std::string::npos) {
      generatedFile = entry.path().string();
      break;
    }
  }
  assert(!generatedFile.empty());

  // Read file content
  std::ifstream f(generatedFile, std::ios::binary | std::ios::ate);
  assert(f.is_open());
  std::streamsize compressedSize = f.tellg();
  assert(compressedSize > 0);
  f.seekg(0, std::ios::beg);
  std::vector<uint8_t> compressedData(compressedSize);
  f.read(reinterpret_cast<char*>(compressedData.data()), compressedSize);
  f.close();

  // Decompress using Brotli
  std::vector<uint8_t> decompressed(65536);
  size_t decodedSize = decompressed.size();
  BrotliDecoderResult decResult = BrotliDecoderDecompress(
      compressedData.size(), compressedData.data(), &decodedSize, decompressed.data());
  assert(decResult == BROTLI_DECODER_RESULT_SUCCESS);
  (void)decResult;
  assert(decodedSize > 0);

  // Decode with Brt1StreamDecoder
  Brt1StreamDecoder decoder;
  decoder.Feed(std::string(reinterpret_cast<char*>(decompressed.data()), decodedSize));
  std::unordered_map<std::string, double> record;
  std::string err;

  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MagicReceived);
  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MetadataReceived);
  assert(decoder.GetMetadata().trackName == "Silverstone");
  assert(decoder.GetMetadata().driverName == "Alice");

  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
  assert(IsClose(record["x"], 10.0, 1e-3));
  assert(IsClose(record["Speed"], 30.0, 1e-2));

  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::SampleDecoded);
  assert(IsClose(record["x"], 10.1, 1e-3));

  assert(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::EndOfStream);

  std::filesystem::remove_all(tempLogDir, ec);
  std::cout << "TestFileSinkBrotliBrt1 passed!" << std::endl;
}

void TestCommandSinkSignalling() {
  std::wstring tempLogPath = L"test_cmdsink.log";
  std::error_code ec;
  std::filesystem::remove(tempLogPath, ec);
  Logger logger;
  logger.Open(tempLogPath);

  Sink::SessionMetadata meta;
  meta.trackName = "Rowrah";
  meta.date = "2026-11-11";
  meta.time = "19:00:00";
  meta.driverName = "KartDriver";
  meta.league = "kartsim";
  meta.className = "Senior MAX";
  meta.sessionName = "Race";
  meta.kartNumber = "55";

  auto startTp = std::chrono::system_clock::from_time_t(1770000000);
  std::string payload = CommandSink::BuildPayloadJson(
      "active", startTp, "KartDriver_55_Rowrah", meta, "https://brbrdb.brbrkitten.com", "key_rf2");

  assert(payload.find("\"state\":\"active\"") != std::string::npos);
  assert(payload.find("\"Track name\":\"Rowrah\"") != std::string::npos);
  assert(payload.find("\"Driver name\":\"KartDriver\"") != std::string::npos);
  assert(payload.find("\"kart_number\":\"55\"") != std::string::npos);
  assert(payload.find("\"track_name\"") == std::string::npos);
  assert(payload.find("\"api_key\":\"key_rf2\"") != std::string::npos);
  assert(payload.find("\"upload_targets\"") != std::string::npos);

  std::vector<UploadTargetInfo> multiTargets = {
      {"https://brbrdb.brbrkitten.com", "key_rf2", 5, 10},
      {"http://127.0.0.1:18922", "", 0, 0},
  };
  std::string multiPayload = CommandSink::BuildPayloadJson(
      "active", startTp, "KartDriver_55_Rowrah", meta, multiTargets);
  assert(multiPayload.find("\"upload_target\":{\"api_key\":\"key_rf2\",\"server_address\":\"https://brbrdb.brbrkitten.com\"}") !=
             std::string::npos ||
         (multiPayload.find("\"upload_target\"") != std::string::npos &&
          multiPayload.find("\"server_address\":\"https://brbrdb.brbrkitten.com\"") != std::string::npos));
  assert(multiPayload.find("\"http://127.0.0.1:18922\"") != std::string::npos);
  assert(multiPayload.find("\"max_retries\":0") != std::string::npos);
  assert(multiPayload.find("\"buffer_duration_minutes\":0") != std::string::npos);
  assert(multiPayload.find("\"max_retries\":5") != std::string::npos);
  assert(multiPayload.find("\"buffer_duration_minutes\":10") != std::string::npos);

  {
    CommandSink sink("http://127.0.0.1:18998", "https://brbrdb.brbrkitten.com", "key_rf2",
                     logger, std::chrono::milliseconds(10));
    sink(Sink::StartSession{startTp, "tag", meta});
    sink(Sink::Line{"", false, {0.0, 1.0}});
    sink(Sink::EndSession{});
  }

  logger.Close();
  std::filesystem::remove(tempLogPath, ec);
  std::cout << "TestCommandSinkSignalling passed!" << std::endl;
}

void Require(bool cond, const char* expr) {
  if (!cond) {
    throw std::runtime_error(std::string("Test assertion failed: ") + expr);
  }
}
#define TEST_REQUIRE(expr) Require((expr), #expr)

void TestCameraConfigParsing() {
  std::filesystem::path tempUserData = std::filesystem::path(GetCurrentModuleDirectory()) / L"test_cam_userdata";
  std::error_code ec;
  std::filesystem::remove_all(tempUserData, ec);
  std::filesystem::create_directories(tempUserData / "player", ec);

  // Write Config_DX11.ini
  {
    std::ofstream f(tempUserData / "Config_DX11.ini");
    f << "//[[gMa1.002f (c)2016]]\n"
      << "[COMPONENTS]\n"
      << "VideoResW=2560\n"
      << "VideoResH=1440\n"
      << "WindowedMode=1\n"
      << "Borderless=1\n"
      << "SubViews=0\n"
      << "UseSubViewParams=1\n"
      << "ViewParams=(0.600, 0.340, 0.580, 45.000, 0.015) // comment with parens (m)\n"
      << "LeftView=(0.600, 0.340, 0.580, 45.000, 0.015)\n"
      << "RightView=(0.600, 0.340, 0.580, 45.000, 0.015)\n"
      << "CustomVidRes=(0, 0)\n";
  }

  // Case 1: player.JSON has Vertical FOV Degrees = 9 (Default) and all_vehicles.ini has FOV=0 -> fallback_default 50.0
  {
    std::ofstream f(tempUserData / "player" / "player.JSON");
    f << "{\n"
      << "  \"DRIVER\": {\n"
      << "    \"Vehicle File\": \"C:\\\\rf2\\\\Installed\\\\Vehicles\\\\KSP\\\\4.03\\\\25_KSP_IWC_5.VEH\"\n"
      << "  },\n"
      << "  \"Graphic Options\": {\n"
      << "    \"Vertical FOV Degrees\": 9\n"
      << "  }\n"
      << "}\n";
  }
  {
    std::ofstream f(tempUserData / "player" / "all_vehicles.ini");
    f << "[VEHICLE]\n"
      << "ID=10\n"
      << "File=\"C:\\rf2\\Installed\\Vehicles\\KSP\\4.01\\25_KSP_IWC_5.VEH\"\n"
      << "MetersDriven=100\n"
      << "FOV=38\n\n"
      << "[VEHICLE]\n"
      << "ID=11\n"
      << "File=\"C:\\rf2\\Installed\\Vehicles\\KSP\\4.03\\25_KSP_IWC_5.VEH\"\n"
      << "MetersDriven=5000\n"
      << "FOV=0\n";
  }

  std::string warn;
  CameraProjectionInfo proj1 = ResolveCameraProjection(tempUserData, "player", "Josh Irfan #5", nullptr, &warn);
  TEST_REQUIRE(proj1.enabled);
  TEST_REQUIRE(IsClose(proj1.vfovDeg, 50.0));
  TEST_REQUIRE(!warn.empty());
  TEST_REQUIRE(proj1.resolutionW == 2560 && proj1.resolutionH == 1440);

  // Case 2: player.JSON sets explicit Vertical FOV Degrees = 43 -> uses player.JSON FOV
  {
    std::ofstream f(tempUserData / "player" / "player.JSON");
    f << "{\n"
      << "  \"DRIVER\": {\n"
      << "    \"Vehicle File\": \"C:\\\\rf2\\\\Installed\\\\Vehicles\\\\KSP\\\\4.03\\\\25_KSP_IWC_5.VEH\"\n"
      << "  },\n"
      << "  \"Graphic Options\": {\n"
      << "    \"Vertical FOV Degrees\": 43\n"
      << "  }\n"
      << "}\n";
  }
  warn.clear();
  CameraProjectionInfo proj2 = ResolveCameraProjection(tempUserData, "player", "Josh Irfan #5", nullptr, &warn);
  TEST_REQUIRE(IsClose(proj2.vfovDeg, 43.0));
  TEST_REQUIRE(warn.empty());

  // Case 3: all_vehicles.ini sets per-vehicle FOV=36 on exact 4.03 path -> overrides player.JSON
  {
    std::ofstream f(tempUserData / "player" / "all_vehicles.ini");
    f << "[VEHICLE]\n"
      << "ID=11\n"
      << "File=\"C:\\rf2\\Installed\\Vehicles\\KSP\\4.03\\25_KSP_IWC_5.VEH\"\n"
      << "MetersDriven=5000\n"
      << "FOV=36\n";
  }
  CameraProjectionInfo proj3 = ResolveCameraProjection(tempUserData, "player", "Josh Irfan #5", nullptr, &warn);
  TEST_REQUIRE(IsClose(proj3.vfovDeg, 36.0));

  // Case 4: CustomVidRes overrides VideoResW/VideoResH
  {
    std::ofstream f(tempUserData / "Config_DX11.ini");
    f << "[COMPONENTS]\n"
      << "VideoResW=1920\n"
      << "VideoResH=1080\n"
      << "CustomVidRes=(3440, 1440)\n";
  }
  CameraProjectionInfo proj4 = ResolveCameraProjection(tempUserData, "player", "Josh Irfan #5", nullptr, &warn);
  TEST_REQUIRE(proj4.resolutionW == 3440 && proj4.resolutionH == 1440);

  std::filesystem::remove_all(tempUserData, ec);
  std::cout << "TestCameraConfigParsing passed!" << std::endl;
}

void TestCameraTelemetryEndToEnd() {
  std::wstring moduleDir = GetCurrentModuleDirectory();
  std::wstring configPath = GetConfigFilePath();
  std::wstring tempRoot = moduleDir + L"\\test_cam_e2e";
  std::wstring tempUserData = tempRoot + L"\\UserData";
  std::wstring tempLogDir = tempUserData + L"\\BrBrDbTelemetry";
  std::error_code ec;
  std::filesystem::remove_all(tempRoot, ec);
  std::filesystem::create_directories(tempUserData + L"\\player", ec);
  std::filesystem::create_directories(tempLogDir, ec);

  {
    std::ofstream f(std::filesystem::path(tempUserData) / "Config_DX11.ini");
    f << "[COMPONENTS]\n"
      << "VideoResW=1920\n"
      << "VideoResH=1080\n"
      << "SubViews=0\n"
      << "ViewParams=(0.540, 0.340, 0.600, 15.000, 0.037)\n";
  }
  {
    std::ofstream f(std::filesystem::path(tempUserData) / "player" / "player.JSON");
    f << "{ \"Graphic Options\": { \"Vertical FOV Degrees\": 48 } }\n";
  }

  std::wstring backupConfigPath = configPath + L".bak";
  if (std::filesystem::exists(configPath)) {
    std::filesystem::copy_file(configPath, backupConfigPath, std::filesystem::copy_options::overwrite_existing, ec);
  }

  PluginConfig testConfig;
  testConfig.carNameRegexp = ".*";
  testConfig.allParticipantsInRace = false;
  testConfig.collectCameraOrientation = true;
  testConfig.league = "kartsim";
  SinkConfig fSink;
  fSink.type = "file";
  fSink.path = std::filesystem::path(tempLogDir).string();
  fSink.enabled = true;
  testConfig.sinks.push_back(fSink);
  SavePluginConfig(configPath, testConfig);

  {
    BrBrDbTelemetryPlugin plugin(tempLogDir);
    plugin.Startup(7);
    TEST_REQUIRE(plugin.WantsGraphicsUpdates() == true);

    EnvironmentInfoV01 env = {};
    std::string userDataStr = std::filesystem::path(tempUserData).string();
    env.mPath[0] = userDataStr.c_str();
    plugin.SetEnvironment(env);

    ScoringInfoV01 scoring = {};
    std::strcpy(scoring.mTrackName, "Buckmore Park");
    std::strcpy(scoring.mPlrFileName, "player");
    scoring.mSession = 1;
    scoring.mNumVehicles = 1;

    VehicleScoringInfoV01 vehicle = {};
    vehicle.mID = 1;
    std::strcpy(vehicle.mDriverName, "GazeDriver");
    std::strcpy(vehicle.mVehicleName, "KSP Cadet #7");
    std::strcpy(vehicle.mVehicleClass, "IAME Cadet");
    vehicle.mIsPlayer = true;
    scoring.mVehicle = &vehicle;

    plugin.EnterRealtime();
    plugin.UpdateScoring(scoring);

    // 1. Cockpit camera (mCameraType = 1) rotated 90 deg around Y
    GraphicsInfoV02 gfx = {};
    gfx.mID = 1;
    gfx.mCameraType = 1; // cockpit
    gfx.mCamPos.Set(12.5, 0.85, -34.2);
    gfx.mCamOri[0].Set(0.0, 0.0, 1.0);
    gfx.mCamOri[1].Set(0.0, 1.0, 0.0);
    gfx.mCamOri[2].Set(-1.0, 0.0, 0.0);
    plugin.UpdateGraphics(gfx);

    TelemInfoV01 telem = {};
    telem.mID = 1;
    telem.mElapsedTime = 1.0;
    telem.mPos.Set(12.4, 0.2, -34.0);
    telem.mOri[0].Set(1.0, 0.0, 0.0);
    telem.mOri[1].Set(0.0, 1.0, 0.0);
    telem.mOri[2].Set(0.0, 0.0, 1.0);
    std::strcpy(telem.mVehicleName, "KSP Cadet #7");
    std::strcpy(telem.mTrackName, "Buckmore Park");
    telem.mWheel[0].mGripFract = 0.97;
    telem.mWheel[1].mGripFract = 0.25;
    telem.mWheel[2].mGripFract = 1.0005;   // overshoot -> clamps to 0.0%
    telem.mWheel[3].mGripFract = -0.0004;  // overshoot -> clamps to 100.0%
    telem.mWheel[0].mTemperature[1] = 323.15;
    telem.mWheel[0].mTireCarcassTemperature = 318.15;
    plugin.UpdateTelemetry(telem);

    // 2. Switch to Trackside camera (mCameraType = 4) -> camera channels must become NaN
    gfx.mCameraType = 4;
    plugin.UpdateGraphics(gfx);
    telem.mElapsedTime = 1.01;
    plugin.UpdateTelemetry(telem);

    // 3. Switch back to TV Cockpit camera (mCameraType = 0) -> triggers keyframe recovery from NaN
    gfx.mCameraType = 0;
    gfx.mCamPos.Set(13.0, 0.90, -35.0);
    plugin.UpdateGraphics(gfx);
    telem.mElapsedTime = 1.02;
    plugin.UpdateTelemetry(telem);

    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    plugin.ExitRealtime();
    plugin.Shutdown();

    std::string generatedFile;
    for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
      if (entry.path().filename().string().find(".brt1.br") != std::string::npos) {
        generatedFile = entry.path().string();
        break;
      }
    }
    TEST_REQUIRE(!generatedFile.empty());

    std::string decompressed = DecompressBrotliFile(generatedFile);
    TEST_REQUIRE(!decompressed.empty());

    Brt1StreamDecoder decoder;
    decoder.Feed(decompressed);
    std::unordered_map<std::string, double> rec;
    std::string err;

    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::MagicReceived);
    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::MetadataReceived);
    TEST_REQUIRE(decoder.GetChannels().size() == 68);
    TEST_REQUIRE(decoder.GetMetadata().cameraProjection.enabled);
    TEST_REQUIRE(IsClose(decoder.GetMetadata().cameraProjection.vfovDeg, 48.0));
    TEST_REQUIRE(decoder.GetMetadata().cameraProjection.resolutionW == 1920);
    TEST_REQUIRE(decoder.GetMetadata().cameraProjection.resolutionH == 1080);

    // Sample 1: valid cockpit camera
    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
    TEST_REQUIRE(IsClose(rec["Local Cam Pos X"], 12.5, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Pos Y"], 0.85, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Pos Z"], -34.2, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Quat X"], 0.0, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Quat Y"], 0.0, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Quat Z"], -0.70710678, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Quat W"], 0.70710678, 1e-3));
    TEST_REQUIRE(IsClose(rec["Slide Pct FL"], 3.0, 0.1));
    TEST_REQUIRE(IsClose(rec["Slide Pct FR"], 75.0, 0.1));
    TEST_REQUIRE(IsClose(rec["Slide Pct RL"], 0.0, 0.1));
    TEST_REQUIRE(IsClose(rec["Slide Pct RR"], 100.0, 0.1));
    TEST_REQUIRE(IsClose(rec["Tyre Surf Temp FL"], 50.0, 0.01));
    TEST_REQUIRE(IsClose(rec["Tyre Carcass Temp FL"], 45.0, 0.01));

    // Sample 2: trackside camera -> NaN
    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::SampleDecoded);
    TEST_REQUIRE(std::isnan(rec["Local Cam Pos X"]));
    TEST_REQUIRE(std::isnan(rec["Local Cam Quat W"]));

    // Sample 3: TV cockpit -> Baseline keyframe with recovered camera values
    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::BaselineReceived);
    TEST_REQUIRE(IsClose(rec["Local Cam Pos X"], 13.0, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Pos Y"], 0.90, 1e-3));
    TEST_REQUIRE(IsClose(rec["Local Cam Pos Z"], -35.0, 1e-3));
    TEST_REQUIRE(!std::isnan(rec["Local Cam Quat W"]));

    TEST_REQUIRE(decoder.Step(rec, err) == Brt1StreamDecoder::StepResult::EndOfStream);
  }

  if (std::filesystem::exists(backupConfigPath)) {
    std::filesystem::copy_file(backupConfigPath, configPath, std::filesystem::copy_options::overwrite_existing, ec);
    std::filesystem::remove(backupConfigPath, ec);
  } else {
    std::filesystem::remove(configPath, ec);
  }
  std::filesystem::remove_all(tempRoot, ec);
  std::cout << "TestCameraTelemetryEndToEnd passed!" << std::endl;
}

struct RecordedHttpRequest {
  std::string method;
  std::string path;
  std::map<std::string, std::string> headers;
  size_t httpChunkCount = 0;
  size_t compressedBytes = 0;
  BrotliDecoderResult lastBrotliResult = BROTLI_DECODER_RESULT_NEEDS_MORE_INPUT;
  bool magicSeen = false;
  bool eosSeen = false;
  Brt1SessionMetadata metadata;
  std::vector<std::unordered_map<std::string, double>> decodedSamples;
  std::string brt1Error;
  bool completed = false;
};

class LoopbackBrotliHttpServer {
public:
  explicit LoopbackBrotliHttpServer(std::map<size_t, int> statusOverrides = {})
      : statusOverrides_(std::move(statusOverrides)) {
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
      throw std::runtime_error("WSAStartup failed");
    }
    wsaInitialized_ = true;

    listenSock_ = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (listenSock_ == INVALID_SOCKET) {
      throw std::runtime_error("socket() failed");
    }

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    if (bind(listenSock_, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == SOCKET_ERROR) {
      closesocket(listenSock_);
      listenSock_ = INVALID_SOCKET;
      throw std::runtime_error("bind() failed");
    }

    int addrLen = sizeof(addr);
    if (getsockname(listenSock_, reinterpret_cast<sockaddr*>(&addr), &addrLen) == SOCKET_ERROR) {
      closesocket(listenSock_);
      listenSock_ = INVALID_SOCKET;
      throw std::runtime_error("getsockname() failed");
    }
    port_ = ntohs(addr.sin_port);

    if (listen(listenSock_, SOMAXCONN) == SOCKET_ERROR) {
      closesocket(listenSock_);
      listenSock_ = INVALID_SOCKET;
      throw std::runtime_error("listen() failed");
    }

    acceptThread_ = std::thread(&LoopbackBrotliHttpServer::AcceptLoop, this);
  }

  ~LoopbackBrotliHttpServer() {
    Stop();
    if (wsaInitialized_) {
      WSACleanup();
    }
  }

  void Stop() {
    bool expected = false;
    if (stopped_.compare_exchange_strong(expected, true)) {
      if (listenSock_ != INVALID_SOCKET) {
        closesocket(listenSock_);
        listenSock_ = INVALID_SOCKET;
      }
      if (acceptThread_.joinable()) {
        acceptThread_.join();
      }
    }
  }

  std::string BaseUrl() const {
    return "http://127.0.0.1:" + std::to_string(port_);
  }

  bool WaitForDecodedSamples(size_t reqIndex, size_t minSamples, std::chrono::milliseconds timeout) {
    std::unique_lock<std::mutex> lock(mutex_);
    return cv_.wait_for(lock, timeout, [&]() {
      return reqIndex < requests_.size() && requests_[reqIndex].decodedSamples.size() >= minSamples;
    });
  }

  bool WaitForCompletedRequests(size_t count, std::chrono::milliseconds timeout) {
    std::unique_lock<std::mutex> lock(mutex_);
    return cv_.wait_for(lock, timeout, [&]() {
      size_t completed = 0;
      for (const auto& r : requests_) {
        if (r.completed) {
          ++completed;
        }
      }
      return completed >= count;
    });
  }

  std::vector<RecordedHttpRequest> SnapshotRequests() {
    std::lock_guard<std::mutex> lock(mutex_);
    return requests_;
  }

private:
  bool wsaInitialized_ = false;
  SOCKET listenSock_ = INVALID_SOCKET;
  uint16_t port_ = 0;
  std::atomic<bool> stopped_{false};
  std::map<size_t, int> statusOverrides_;
  std::mutex mutex_;
  std::condition_variable cv_;
  std::vector<RecordedHttpRequest> requests_;
  std::thread acceptThread_;

  static std::string ToLowerAscii(std::string s) {
    for (char& c : s) {
      c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    }
    return s;
  }

  static std::string TrimAscii(const std::string& s) {
    size_t start = 0;
    while (start < s.size() && (s[start] == ' ' || s[start] == '\t' || s[start] == '\r' || s[start] == '\n')) {
      ++start;
    }
    size_t end = s.size();
    while (end > start && (s[end - 1] == ' ' || s[end - 1] == '\t' || s[end - 1] == '\r' || s[end - 1] == '\n')) {
      --end;
    }
    return s.substr(start, end - start);
  }

  struct SocketReader {
    SOCKET sock;
    std::string buf;

    bool FillMore() {
      char tmp[4096];
      int n = recv(sock, tmp, static_cast<int>(sizeof(tmp)), 0);
      if (n <= 0) {
        return false;
      }
      buf.append(tmp, static_cast<size_t>(n));
      return true;
    }

    bool ReadUntil(const std::string& delim, std::string& out) {
      for (;;) {
        size_t pos = buf.find(delim);
        if (pos != std::string::npos) {
          size_t total = pos + delim.size();
          out = buf.substr(0, total);
          buf.erase(0, total);
          return true;
        }
        if (!FillMore()) {
          return false;
        }
      }
    }

    bool ReadExact(size_t count, std::string& out) {
      while (buf.size() < count) {
        if (!FillMore()) {
          return false;
        }
      }
      out = buf.substr(0, count);
      buf.erase(0, count);
      return true;
    }
  };

  void AcceptLoop() {
    while (!stopped_) {
      SOCKET clientSock = accept(listenSock_, nullptr, nullptr);
      if (clientSock == INVALID_SOCKET) {
        break;
      }
      HandleClient(clientSock);
      closesocket(clientSock);
    }
  }

  void HandleClient(SOCKET clientSock) {
    DWORD timeoutMs = 5000;
    setsockopt(clientSock, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeoutMs), sizeof(timeoutMs));

    SocketReader reader{clientSock, ""};
    std::string headerBlock;
    if (!reader.ReadUntil("\r\n\r\n", headerBlock)) {
      return;
    }

    RecordedHttpRequest initReq;
    size_t lineStart = 0;
    bool firstLine = true;
    while (lineStart < headerBlock.size()) {
      size_t lineEnd = headerBlock.find("\r\n", lineStart);
      if (lineEnd == std::string::npos) break;
      std::string line = headerBlock.substr(lineStart, lineEnd - lineStart);
      lineStart = lineEnd + 2;
      if (line.empty()) break;

      if (firstLine) {
        firstLine = false;
        std::istringstream iss(line);
        iss >> initReq.method >> initReq.path;
      } else {
        size_t colon = line.find(':');
        if (colon != std::string::npos) {
          std::string name = ToLowerAscii(TrimAscii(line.substr(0, colon)));
          std::string val = TrimAscii(line.substr(colon + 1));
          initReq.headers[name] = val;
        }
      }
    }

    size_t reqIndex = 0;
    {
      std::lock_guard<std::mutex> lock(mutex_);
      reqIndex = requests_.size();
      requests_.push_back(std::move(initReq));
      cv_.notify_all();
    }

    BrotliDecoderState* dec = BrotliDecoderCreateInstance(nullptr, nullptr, nullptr);
    Brt1StreamDecoder brt1;

    std::string te;
    {
      std::lock_guard<std::mutex> lock(mutex_);
      auto it = requests_[reqIndex].headers.find("transfer-encoding");
      if (it != requests_[reqIndex].headers.end()) {
        te = ToLowerAscii(it->second);
      }
    }

    if (te.find("chunked") != std::string::npos) {
      for (;;) {
        std::string sizeLine;
        if (!reader.ReadUntil("\r\n", sizeLine)) {
          break;
        }
        std::string sizeToken = TrimAscii(sizeLine);
        size_t semi = sizeToken.find(';');
        if (semi != std::string::npos) {
          sizeToken = sizeToken.substr(0, semi);
        }
        if (sizeToken.empty()) {
          continue;
        }
        size_t chunkSize = std::stoul(sizeToken, nullptr, 16);
        if (chunkSize == 0) {
          // Consume trailing headers until empty CRLF
          for (;;) {
            std::string trailer;
            if (!reader.ReadUntil("\r\n", trailer) || trailer == "\r\n") {
              break;
            }
          }
          break;
        }

        std::string chunkData;
        std::string crlf;
        if (!reader.ReadExact(chunkSize, chunkData) || !reader.ReadExact(2, crlf)) {
          break;
        }

        std::string decompressedBatch;
        BrotliDecoderResult decResult = BROTLI_DECODER_RESULT_NEEDS_MORE_INPUT;
        if (dec) {
          const uint8_t* nextIn = reinterpret_cast<const uint8_t*>(chunkData.data());
          size_t availIn = chunkData.size();
          do {
            uint8_t outBuf[8192];
            uint8_t* nextOut = outBuf;
            size_t availOut = sizeof(outBuf);
            decResult = BrotliDecoderDecompressStream(
                dec, &availIn, &nextIn, &availOut, &nextOut, nullptr);
            size_t produced = sizeof(outBuf) - availOut;
            if (produced > 0) {
              decompressedBatch.append(reinterpret_cast<const char*>(outBuf), produced);
            }
          } while (availIn > 0 || decResult == BROTLI_DECODER_RESULT_NEEDS_MORE_OUTPUT);
        }

        std::lock_guard<std::mutex> lock(mutex_);
        auto& req = requests_[reqIndex];
        req.httpChunkCount++;
        req.compressedBytes += chunkData.size();
        req.lastBrotliResult = decResult;

        if (!decompressedBatch.empty()) {
          brt1.Feed(decompressedBatch);
          std::unordered_map<std::string, double> record;
          std::string err;
          for (;;) {
            auto step = brt1.Step(record, err);
            if (step == Brt1StreamDecoder::StepResult::NeedMoreData) {
              break;
            }
            if (step == Brt1StreamDecoder::StepResult::MagicReceived) {
              req.magicSeen = true;
            } else if (step == Brt1StreamDecoder::StepResult::MetadataReceived) {
              req.metadata = brt1.GetMetadata();
            } else if (step == Brt1StreamDecoder::StepResult::BaselineReceived ||
                       step == Brt1StreamDecoder::StepResult::SampleDecoded) {
              req.decodedSamples.push_back(record);
            } else if (step == Brt1StreamDecoder::StepResult::EndOfStream) {
              req.eosSeen = true;
              break;
            } else if (step == Brt1StreamDecoder::StepResult::Error) {
              req.brt1Error = err;
              break;
            }
          }
        }
        cv_.notify_all();
      }
    }

    if (dec) {
      BrotliDecoderDestroyInstance(dec);
    }

    int statusCode = 200;
    auto ovIt = statusOverrides_.find(reqIndex);
    if (ovIt != statusOverrides_.end()) {
      statusCode = ovIt->second;
    }

    std::string resp = statusCode == 200
        ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"
        : "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 3\r\nConnection: close\r\n\r\nerr";
    send(clientSock, resp.data(), static_cast<int>(resp.size()), 0);

    {
      std::lock_guard<std::mutex> lock(mutex_);
      requests_[reqIndex].completed = true;
      cv_.notify_all();
    }
  }
};

void TestHttpSinkFlushIntervalDefaults() {
  assert(IsLocalhostAddress("http://127.0.0.1:18922"));
  assert(IsLocalhostAddress("http://localhost:18922"));
  assert(IsLocalhostAddress("http://[::1]:18922"));
  assert(IsLocalhostAddress("127.0.0.1:18922/api/upload/stream"));
  assert(IsLocalhostAddress("HTTP://LOCALHOST:8080"));
  assert(!IsLocalhostAddress("https://brbrdb.brbrkitten.com"));
  assert(!IsLocalhostAddress("http://example.com:8080"));
  assert(!IsLocalhostAddress(""));

  Logger logger;
  std::atomic<int> activeUploads{0};

  HttpSink remoteSink("https://brbrdb.brbrkitten.com", "", logger, activeUploads);
  assert(remoteSink.GetFlushInterval() == std::chrono::milliseconds(50));

  HttpSink localIpSink("http://127.0.0.1:18922", "", logger, activeUploads);
  assert(localIpSink.GetFlushInterval() == std::chrono::milliseconds(10));

  HttpSink localNameSink("http://localhost:18922", "", logger, activeUploads);
  assert(localNameSink.GetFlushInterval() == std::chrono::milliseconds(10));

  HttpSink localV6Sink("http://[::1]:18922", "", logger, activeUploads);
  assert(localV6Sink.GetFlushInterval() == std::chrono::milliseconds(10));

  HttpSink explicitLocalSink("http://127.0.0.1:18922", "", logger, activeUploads,
                             std::chrono::minutes(10), std::chrono::minutes(10), 8,
                             std::chrono::seconds(60), 3, std::chrono::milliseconds(50));
  assert(explicitLocalSink.GetFlushInterval() == std::chrono::milliseconds(50));

  std::cout << "TestHttpSinkFlushIntervalDefaults passed!" << std::endl;
}

void TestHttpSinkBrotliStreamingAndBuffering() {
  LoopbackBrotliHttpServer server;
  Logger logger;
  std::atomic<int> activeUploads{0};

  Sink::SessionMetadata meta;
  meta.trackName = "Rowrah";
  meta.driverName = "BrotliTester";
  meta.date = "2026-12-17";
  meta.time = "09:40:00";

  std::vector<double> baseSample(61, 0.0);
  baseSample[0] = 1778423400.0;
  baseSample[1] = 10.0;
  baseSample[2] = 20.0;
  baseSample[3] = 25.0;

  SafeQueue<Sink::Message> queue;
  {
    auto httpSink = std::make_unique<HttpSink>(
        server.BaseUrl(), "test_key", logger, activeUploads,
        std::chrono::minutes(10),
        std::chrono::minutes(10),
        8,
        std::chrono::seconds(60),
        3,
        std::chrono::milliseconds(50));
    SinkWorker worker(std::move(httpSink), queue.reader());

    queue.Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});

    // Send 3 samples in an immediate burst (0 ms spacing) and wait WITHOUT EndSession.
    // The 50 ms idle timeout in SinkWorker must flush them live.
    for (int i = 0; i < 3; ++i) {
      auto s = baseSample;
      s[0] += i * 0.01;
      s[1] += i * 0.5;
      queue.Push(Sink::Line{"", false, s});
    }

    bool burstArrived = server.WaitForDecodedSamples(0, 3, std::chrono::milliseconds(1500));
    assert(burstArrived);
    (void)burstArrived;

    auto midSnap = server.SnapshotRequests();
    assert(midSnap.size() == 1);
    assert(midSnap[0].headers["content-encoding"] == "br");
    assert(midSnap[0].magicSeen);
    assert(!midSnap[0].eosSeen);
    // 1 chunk for magic+metadata + 1 coalesced chunk for the 3-sample burst (<= 2 total)
    assert(midSnap[0].httpChunkCount <= 2);

    // Send 10 more samples at 15 ms spacing (~150 ms) and verify live incremental arrival
    for (int i = 3; i < 13; ++i) {
      std::this_thread::sleep_for(std::chrono::milliseconds(15));
      auto s = baseSample;
      s[0] += i * 0.01;
      s[1] += i * 0.5;
      queue.Push(Sink::Line{"", false, s});
    }

    bool allArrived = server.WaitForDecodedSamples(0, 13, std::chrono::milliseconds(1500));
    assert(allArrived);
    (void)allArrived;

    auto preEndSnap = server.SnapshotRequests();
    assert(preEndSnap[0].decodedSamples.size() == 13);
    assert(!preEndSnap[0].eosSeen);
    // Buffering coalesces 13 samples into fewer HTTP chunks than 1 + 13 = 14
    assert(preEndSnap[0].httpChunkCount < 10);

    queue.Push(Sink::EndSession{});
    queue.SignalShutdown();
  }

  assert(server.WaitForCompletedRequests(1, std::chrono::milliseconds(2000)));
  auto reqs = server.SnapshotRequests();
  assert(reqs.size() == 1);
  assert(reqs[0].headers["content-encoding"] == "br");
  assert(reqs[0].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS);
  assert(reqs[0].eosSeen);
  assert(reqs[0].brt1Error.empty());
  assert(reqs[0].metadata.trackName == "Rowrah");
  assert(reqs[0].metadata.driverName == "BrotliTester");
  assert(reqs[0].decodedSamples.size() == 13);
  for (size_t i = 0; i < 13; ++i) {
    assert(IsClose(reqs[0].decodedSamples[i]["x"], 10.0 + i * 0.5, 1e-3));
  }

  std::cout << "TestHttpSinkBrotliStreamingAndBuffering passed!" << std::endl;
}

void TestHttpSinkBrotliRolloverAndRetry() {
  // Part A: Proactive rollover produces two independent valid Brotli streams
  {
    LoopbackBrotliHttpServer server;
    Logger logger;
    std::atomic<int> activeUploads{0};

    Sink::SessionMetadata meta;
    meta.trackName = "Silverstone";
    meta.driverName = "RolloverTester";

    std::vector<double> baseSample(61, 0.0);
    baseSample[0] = 1778423400.0;
    baseSample[1] = 1.0;

    SafeQueue<Sink::Message> queue;
    {
      auto httpSink = std::make_unique<HttpSink>(
          server.BaseUrl(), "key1", logger, activeUploads,
          std::chrono::minutes(10),
          std::chrono::minutes(10),
          8,
          std::chrono::seconds(1),
          3,
          std::chrono::milliseconds(20));
      SinkWorker worker(std::move(httpSink), queue.reader());

      queue.Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});
      for (int i = 0; i < 3; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i;
        queue.Push(Sink::Line{"", false, s});
      }
      assert(server.WaitForDecodedSamples(0, 3, std::chrono::milliseconds(1500)));

      std::this_thread::sleep_for(std::chrono::milliseconds(1100));

      for (int i = 3; i < 6; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i;
        queue.Push(Sink::Line{"", false, s});
      }
      queue.Push(Sink::EndSession{});
      queue.SignalShutdown();
    }

    assert(server.WaitForCompletedRequests(2, std::chrono::milliseconds(2000)));
    auto reqs = server.SnapshotRequests();
    assert(reqs.size() == 2);
    for (size_t r = 0; r < 2; ++r) {
      assert(reqs[r].headers["content-encoding"] == "br");
      assert(reqs[r].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS);
      assert(reqs[r].magicSeen);
      assert(reqs[r].eosSeen);
      assert(reqs[r].brt1Error.empty());
    }
    assert(reqs[0].decodedSamples.size() == 3);
    assert(reqs[1].decodedSamples.size() == 3);
    assert(IsClose(reqs[1].decodedSamples[0]["x"], 4.0, 1e-3));
    assert(IsClose(reqs[1].decodedSamples[2]["x"], 6.0, 1e-3));
  }

  // Part B: EndSession retry on HTTP 500 produces a complete valid Brotli stream on retry
  {
    LoopbackBrotliHttpServer server({{0, 500}});
    Logger logger;
    std::atomic<int> activeUploads{0};

    Sink::SessionMetadata meta;
    meta.trackName = "Monza";
    meta.driverName = "RetryTester";

    std::vector<double> baseSample(61, 0.0);
    baseSample[0] = 1778423400.0;
    baseSample[1] = 100.0;

    SafeQueue<Sink::Message> queue;
    {
      auto httpSink = std::make_unique<HttpSink>(
          server.BaseUrl(), "key2", logger, activeUploads,
          std::chrono::minutes(10),
          std::chrono::minutes(10),
          8,
          std::chrono::seconds(60),
          2,
          std::chrono::milliseconds(20));
      SinkWorker worker(std::move(httpSink), queue.reader());

      queue.Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});
      for (int i = 0; i < 3; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i * 2.0;
        queue.Push(Sink::Line{"", false, s});
      }
      queue.Push(Sink::EndSession{});
      queue.SignalShutdown();
    }

    assert(server.WaitForCompletedRequests(2, std::chrono::milliseconds(5000)));
    auto reqs = server.SnapshotRequests();
    assert(reqs.size() == 2);
    assert(reqs[1].headers["content-encoding"] == "br");
    assert(reqs[1].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS);
    assert(reqs[1].magicSeen);
    assert(reqs[1].eosSeen);
    assert(reqs[1].brt1Error.empty());
    assert(reqs[1].decodedSamples.size() == 3);
    assert(IsClose(reqs[1].decodedSamples[0]["x"], 100.0, 1e-3));
    assert(IsClose(reqs[1].decodedSamples[2]["x"], 104.0, 1e-3));
  }

  std::cout << "TestHttpSinkBrotliRolloverAndRetry passed!" << std::endl;
}

int main() {
  try {
    std::cout << "Running unit tests for BRT1 Protocol..." << std::endl;
    TestBrt1FramingAndMagic();
    TestBrt1StreamRoundTrip();
    TestBrt1NaNAndKeyframeHandling();
    TestFileSinkBrotliBrt1();
    TestHttpSinkFlushIntervalDefaults();
    TestHttpSinkBrotliStreamingAndBuffering();
    TestHttpSinkBrotliRolloverAndRetry();
    TestCommandSinkSignalling();
    std::cout << "Running unit tests for MatrixToQuaternion..." << std::endl;
    TestIdentityMatrix();
    TestRotation90X();
    TestRotation90Y();
    TestRotation90Z();
    TestVehicleAndCameraNedFrdQuaternions();

    std::cout << "Running unit tests for ParseServerAddress..." << std::endl;
    TestParseServerAddress();

    std::cout << "Running unit tests for PluginConfig (JSON)..." << std::endl;
    TestConfigLoadSave();

    std::cout << "Running unit tests for Logger Critical Error..." << std::endl;
    TestLoggerCriticalError();

    std::cout << "Running unit tests for RetryBackoff..." << std::endl;
    TestRetryBackoff();

    std::cout << "Running unit tests for SanitizeFilename..." << std::endl;
    TestSanitizeFilename();

    std::cout << "Running unit tests for MultiParticipantTelemetry..." << std::endl;
    TestMultiParticipantTelemetry();

    std::cout << "Running unit tests for PlayerOnlyTelemetry..." << std::endl;
    TestPlayerOnlyTelemetry();

    std::cout << "Running unit tests for SinkWorkerGracefulDrain..." << std::endl;
    TestSinkWorkerGracefulDrain();

    std::cout << "Running unit tests for CameraConfigParsing & CameraTelemetryEndToEnd..." << std::endl;
    TestCameraConfigParsing();
    TestCameraTelemetryEndToEnd();

    std::cout << "All unit tests passed successfully!" << std::endl;
    return 0;
  } catch (const std::exception& e) {
    std::cerr << "Test failed with exception: " << e.what() << std::endl;
    return 1;
  }
}
