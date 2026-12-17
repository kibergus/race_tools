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

#include <winsock2.h>
#include <ws2tcpip.h>
#include <iostream>
#include <cassert>
#include <filesystem>
#include <cmath>
#include <cctype>
#include <algorithm>
#include <thread>
#include <chrono>
#include <mutex>
#include <condition_variable>
#include <atomic>
#include <map>
#include <sstream>

#include "ace_shared_memory.h"
#include "mock_shared_memory.h"
#include "telemetry_collector.h"
#include "config.h"
#include "net_utils.h"
#include "sink.h"
#include "logger.h"
#include <brotli/decode.h>

using namespace race_tools;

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

static int g_testsRun = 0;
static int g_testsFailed = 0;

#define TEST_ASSERT(cond, msg) \
  do { \
    if (!(cond)) { \
      std::cerr << "FAILED: " << msg << " (" << __FILE__ << ":" << __LINE__ << ")\n"; \
      g_testsFailed++; \
      return; \
    } \
  } while (0)

#define RUN_TEST(fn) \
  do { \
    g_testsRun++; \
    std::cout << "Running " #fn "... "; \
    int failedBefore = g_testsFailed; \
    fn(); \
    if (g_testsFailed == failedBefore) { \
      std::cout << "[PASS]\n"; \
    } \
  } while (0)

void TestParseServerAddress() {
  auto info1 = ParseServerAddress("https://example.com");
  TEST_ASSERT(info1.useHttps == true, "Expected https");
  TEST_ASSERT(info1.port == INTERNET_DEFAULT_HTTPS_PORT, "Expected 443");
  TEST_ASSERT(info1.host == L"example.com", "Expected example.com");

  auto info2 = ParseServerAddress("http://localhost:8080");
  TEST_ASSERT(info2.useHttps == false, "Expected http");
  TEST_ASSERT(info2.port == 8080, "Expected port 8080");
  TEST_ASSERT(info2.host == L"localhost", "Expected localhost");

  // URL with path
  auto info3 = ParseServerAddress("https://custom.telemetry.org:8443/api/v1/stream");
  TEST_ASSERT(info3.useHttps == true, "Expected https");
  TEST_ASSERT(info3.port == 8443, "Expected port 8443");
  TEST_ASSERT(info3.host == L"custom.telemetry.org", "Expected custom.telemetry.org");
  TEST_ASSERT(info3.path == L"/api/v1/stream", "Expected path /api/v1/stream");

  // IPv6 literal
  auto info4 = ParseServerAddress("http://[::1]:9090");
  TEST_ASSERT(info4.port == 9090, "Expected port 9090");
  TEST_ASSERT(info4.host.find(L"::1") != std::wstring::npos, "Expected IPv6 loopback");
}

void TestConfigSerialization() {
  std::wstring tempPath = std::filesystem::temp_directory_path().wstring() + L"\\test_ace_config.json";

  PluginConfig cfg;
  cfg.league = "unit_test_league";
  cfg.pollingRateHz = 60;
  cfg.carNameRegexp = "Ferrari.*";

  SinkConfig s1;
  s1.type = "file";
  s1.path = "C:\\telemetry";
  s1.enabled = true;
  cfg.sinks.push_back(s1);

  SinkConfig s2;
  s2.type = "http";
  s2.serverAddress = "https://test.server.com";
  s2.apiKey = "secret_key_123";
  s2.enabled = false;
  cfg.sinks.push_back(s2);

  SinkConfig s3;
  s3.type = "command";
  s3.serverAddress = "http://127.0.0.1:18920";
  s3.enabled = true;
  cfg.sinks.push_back(s3);

  DriverNameOverride dno;
  dno.carNameRegexp = "Porsche.*";
  dno.driverName = "Test Driver";
  cfg.driverNameOverrides.push_back(dno);

  cfg.simulators["acr"].league = "wrc_league";
  cfg.simulators["ac"].league = "classic_league";

  SavePluginConfig(tempPath, cfg);
  TEST_ASSERT(std::filesystem::exists(tempPath), "Saved config should exist");

  PluginConfig loaded = LoadPluginConfig(tempPath);
  TEST_ASSERT(loaded.league == "unit_test_league", "League mismatch");
  TEST_ASSERT(loaded.pollingRateHz == 60, "Polling rate mismatch");
  TEST_ASSERT(loaded.carNameRegexp == "Ferrari.*", "Car regexp mismatch");
  TEST_ASSERT(loaded.sinks.size() == 3, "Expected 3 sinks");
  TEST_ASSERT(loaded.sinks[0].type == "file" && loaded.sinks[0].path == "C:\\telemetry", "File sink mismatch");
  TEST_ASSERT(loaded.sinks[1].type == "http" && loaded.sinks[1].apiKey == "secret_key_123", "Http sink mismatch");
  TEST_ASSERT(loaded.sinks[2].type == "command" && loaded.sinks[2].serverAddress == "http://127.0.0.1:18920", "Command sink mismatch");
  TEST_ASSERT(loaded.driverNameOverrides.size() == 1, "Driver override count mismatch");
  TEST_ASSERT(loaded.driverNameOverrides[0].driverName == "Test Driver", "Driver override name mismatch");
  TEST_ASSERT(loaded.simulators.size() == 2, "Expected 2 simulator overrides");
  TEST_ASSERT(loaded.GetLeagueForSim("acr", "acr") == "wrc_league", "ACR league should match override");
  TEST_ASSERT(loaded.GetLeagueForSim("ac", "ac") == "classic_league", "AC league should match override");
  TEST_ASSERT(loaded.GetLeagueForSim("ace", "acevo") == "unit_test_league", "ACE should fall back to root league");

  std::error_code ec;
  std::filesystem::remove(tempPath, ec);
}

void TestDefaultConfig() {
  PluginConfig cfg = MakeDefaultPluginConfig(L"C:\\Telemetry");
  TEST_ASSERT(cfg.simulator == "auto" && cfg.league == "auto", "Default simulator/league should be auto");
  TEST_ASSERT(cfg.sinks.size() == 2, "Default config must have exactly 2 sinks");
  TEST_ASSERT(cfg.sinks[0].type == "file" && cfg.sinks[0].enabled && cfg.sinks[0].path == "C:\\Telemetry",
              "Default file sink mismatch");
  TEST_ASSERT(cfg.sinks[1].type == "http" && !cfg.sinks[1].enabled, "Default http sink must be disabled");

  // Saving into a non-existent directory fails; the daemon must keep the defaults untouched.
  std::wstring badPath = std::filesystem::temp_directory_path().wstring() +
                         L"\\brbr_no_such_dir_" + std::to_wstring(GetCurrentProcessId()) + L"\\cfg.json";
  bool threw = false;
  try {
    SavePluginConfig(badPath, cfg);
  } catch (const std::exception&) {
    threw = true;
  }
  TEST_ASSERT(threw, "SavePluginConfig into missing directory should throw");
  TEST_ASSERT(cfg.sinks.size() == 2, "Failed save must not modify the config");
}

void TestSharedMemoryMappingAndReading() {
  std::wstring physMap = L"Local\\test_unit_phys";
  std::wstring graphMap = L"Local\\test_unit_graph";
  std::wstring statMap = L"Local\\test_unit_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory should initialize");

  SPageFilePhysics physIn{};
  physIn.packetId = 42;
  physIn.speedKmh = 180.5f;
  physIn.gas = 0.85f;
  mock.WritePhysics(physIn);

  SPageFileGraphicEvo graphIn{};
  graphIn.packetId = 100;
  graphIn.status = AC_LIVE; // AC_LIVE
  strcpy_s(graphIn.driver_name, "Max");
  mock.WriteGraphics(graphIn);

  SPageFileStaticEvo statIn{};
  strcpy_s(statIn.track, "Spa");
  strcpy_s(statIn.session_name, "Race");
  strcpy_s(statIn.ac_evo_version, "0.1.0");
  mock.WriteStatic(statIn);

  AceSharedMemoryReader reader;
  reader.SetCustomMapNames(physMap, graphMap, statMap);
  TEST_ASSERT(reader.Connect(), "Reader should connect to mock mappings");

  SPageFilePhysics physOut{};
  TEST_ASSERT(reader.ReadPhysicsResult(physOut) == ShmReadResult::Ok, "Should read physics with ShmReadResult::Ok");
  TEST_ASSERT(reader.ReadPhysics(physOut), "Should read physics");
  TEST_ASSERT(physOut.packetId == 42, "Physics packetId should match");
  TEST_ASSERT(std::abs(physOut.speedKmh - 180.5f) < 0.01f, "Physics speed should match");
  TEST_ASSERT(std::abs(physOut.gas - 0.85f) < 0.01f, "Physics gas should match");

  SPageFileGraphicEvo graphOut{};
  TEST_ASSERT(reader.ReadGraphicsResult(graphOut) == ShmReadResult::Ok, "Should read graphics with ShmReadResult::Ok");
  TEST_ASSERT(reader.ReadGraphics(graphOut), "Should read graphics");
  TEST_ASSERT(graphOut.status == AC_LIVE, "Graphics status should match");
  TEST_ASSERT(strcmp(graphOut.driver_name, "Max") == 0, "Graphics driver name should match");

  SPageFileStaticEvo statOut{};
  TEST_ASSERT(reader.ReadStaticResult(statOut) == ShmReadResult::Ok, "Should read static with ShmReadResult::Ok");
  TEST_ASSERT(reader.ReadStatic(statOut), "Should read static");
  TEST_ASSERT(strcmp(statOut.track, "Spa") == 0, "Static track should match");
  TEST_ASSERT(strcmp(statOut.session_name, "Race") == 0, "Static session should match");
  TEST_ASSERT(strcmp(statOut.ac_evo_version, "0.1.0") == 0, "Static ac_evo_version should match");

  reader.Disconnect();

  // Test disconnection behavior
  TEST_ASSERT(reader.ReadPhysicsResult(physOut) == ShmReadResult::NotConnected,
              "ReadPhysicsResult should return NotConnected when disconnected");
  TEST_ASSERT(!reader.ReadPhysics(physOut), "ReadPhysics should return false when disconnected");

  mock.Shutdown();
}

void TestFormatTelemetryLine() {
  SPageFilePhysics phys{};
  phys.packetId = 123;
  phys.speedKmh = 100.0f;
  phys.gas = 0.5f;
  phys.brake = 0.0f;
  phys.clutch = 0.25f;
  phys.gear = 3; // 2nd gear (3 - 1 = 2)
  phys.steerAngle = 0.1f;
  phys.accG[0] = 0.8f;
  phys.accG[1] = 0.2f;
  phys.accG[2] = 1.0f;
  for (int i = 0; i < 4; ++i) {
    phys.wheelAngularSpeed[i] = 100.0f;
    phys.wheelLoad[i] = 4000.0f;
    phys.tyreTempM[i] = 80.0f;
    phys.tyreCoreTemperature[i] = 85.0f;
  }
  // Set contact points for coordinates testing
  phys.tyreContactPoint[0][0] = 10.0f; phys.tyreContactPoint[0][2] = 20.0f;
  phys.tyreContactPoint[1][0] = 12.0f; phys.tyreContactPoint[1][2] = 20.0f;
  phys.tyreContactPoint[2][0] = 10.0f; phys.tyreContactPoint[2][2] = 16.0f;
  phys.tyreContactPoint[3][0] = 12.0f; phys.tyreContactPoint[3][2] = 16.0f;
  // Average posX = 11.0, posZ = 18.0

  phys.roadTemp = 30.0f;
  phys.airTemp = 20.0f;

  SPageFileGraphicEvo graph{};
  graph.handbrake_percent = 0.15f;
  graph.flag = AC_GREEN_FLAG;

  auto realTime = std::chrono::system_clock::now();
  auto steadyStart = std::chrono::steady_clock::now();
  auto steadyNow = steadyStart + std::chrono::milliseconds(1500);

  std::string line = TelemetryCollector::FormatTelemetryLine(phys, graph, realTime, steadyStart, steadyNow);
  TEST_ASSERT(!line.empty(), "Formatted line should not be empty");
  TEST_ASSERT(line.back() == '\n', "Formatted line should end with newline");
  TEST_ASSERT(line.find("11.00000,18.00000") != std::string::npos, "Should contain accurate tyre contact position");
  TEST_ASSERT(line.find(",25.00000,15.00000,2,") != std::string::npos, "Should contain clutch, handbrake, and gear");
  TEST_ASSERT(line.find("30.00000,20.00000") != std::string::npos, "Should contain road and air temp");

  UnifiedGraphicInfo ug{};
  ug.handbrakePercent = 0.15f;
  ug.flag = static_cast<int>(AC_GREEN_FLAG);
  std::vector<double> values;
  std::string csvOut;
  TelemetryCollector::ExtractTelemetryData(phys, ug, realTime, steadyStart, steadyNow, values, csvOut);
  TEST_ASSERT(!values.empty(), "Extracted values should not be empty");
  TEST_ASSERT(std::abs(values[0] - 1.5) < 1e-6, "BRT1 Time channel (values[0]) must be elapsed seconds since session start (1.5s)");

  // Verify BRT1 channels include Local Ori Quat X/Y/Z/W
  const auto& channels = GetBrBrDaemonBrt1Channels();
  bool hasLocalOriX = false, hasLocalOriY = false, hasLocalOriZ = false, hasLocalOriW = false;
  for (const auto& ch : channels) {
    if (ch.name == "Local Ori Quat X") hasLocalOriX = true;
    if (ch.name == "Local Ori Quat Y") hasLocalOriY = true;
    if (ch.name == "Local Ori Quat Z") hasLocalOriZ = true;
    if (ch.name == "Local Ori Quat W") hasLocalOriW = true;
  }
  TEST_ASSERT(hasLocalOriX && hasLocalOriY && hasLocalOriZ && hasLocalOriW,
              "GetBrBrDaemonBrt1Channels must emit Local Ori Quat X/Y/Z/W");

  // Verify NED + FRD quaternion conventions for AC heading:
  // heading = PI (facing -Z Game North) -> (0, 0, 0, 1)
  constexpr double kPi = 3.14159265358979323846;
  phys.heading = static_cast<float>(kPi);
  phys.pitch = 0.0f;
  phys.roll = 0.0f;
  TelemetryCollector::ExtractTelemetryData(phys, ug, realTime, steadyStart, steadyNow, values, csvOut);
  TEST_ASSERT(std::abs(values[17] - 0.0) < 1e-5, "North qx == 0");
  TEST_ASSERT(std::abs(values[18] - 0.0) < 1e-5, "North qy == 0");
  TEST_ASSERT(std::abs(values[19] - 0.0) < 1e-5, "North qz == 0");
  TEST_ASSERT(std::abs(values[20] - 1.0) < 1e-5, "North qw == 1");

  // Verify tyre temperatures are emitted in Celsius (matching phys.tyreTempM=80, tyreCoreTemperature=85)
  TEST_ASSERT(std::abs(values[54] - 80.0) < 1e-5, "Tyre Surf Temp FL should be 80.0 C");
  TEST_ASSERT(std::abs(values[58] - 85.0) < 1e-5, "Tyre Carcass Temp FL should be 85.0 C");

  // heading = -PI / 2 (facing +X Game East) -> (0, 0, +0.70710678, +0.70710678)
  phys.heading = static_cast<float>(-kPi / 2.0);
  TelemetryCollector::ExtractTelemetryData(phys, ug, realTime, steadyStart, steadyNow, values, csvOut);
  TEST_ASSERT(std::abs(values[17] - 0.0) < 1e-5, "East qx == 0");
  TEST_ASSERT(std::abs(values[18] - 0.0) < 1e-5, "East qy == 0");
  TEST_ASSERT(std::abs(values[19] - 0.70710678) < 1e-5, "East qz == +0.70710678");
  TEST_ASSERT(std::abs(values[20] - 0.70710678) < 1e-5, "East qw == +0.70710678");
}

void TestTelemetryCollectorWithMockSim() {
  std::wstring physMap = L"Local\\test_collector_phys";
  std::wstring graphMap = L"Local\\test_collector_graph";
  std::wstring statMap = L"Local\\test_collector_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory should initialize");

  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\ace_test_logs_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger(tempLogDir + L"\\test.log");

  PluginConfig cfg;
  cfg.league = "unit_test";
  cfg.pollingRateHz = 100;
  SinkConfig fSink;
  fSink.type = "file";
  fSink.path = std::filesystem::path(tempLogDir).string();
  fSink.enabled = true;
  cfg.sinks.push_back(fSink);

  // Same directory spelled differently: must be detected as a duplicate and skipped,
  // otherwise two FileSinks would truncate and write the same CSV concurrently.
  SinkConfig fSinkDup = fSink;
  fSinkDup.path = std::filesystem::path(tempLogDir).string() + "\\.\\";
  cfg.sinks.push_back(fSinkDup);

  auto reader = std::make_shared<AceSharedMemoryReader>();
  reader->SetCustomMapNames(physMap, graphMap, statMap);

  TelemetryCollector collector(reader, cfg, logger, tempLogDir);

  mock.StartSim();
  collector.Start();

  std::this_thread::sleep_for(std::chrono::milliseconds(500));
  TEST_ASSERT(collector.IsSessionActive(), "Collector should detect active session");

  collector.Stop();
  mock.StopSim();
  mock.Shutdown();

  // Verify that at least one .brt1.br file was generated and contains origin metadata
  bool foundLog = false;
  for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
    if (entry.path().filename().string().find(".brt1.br") != std::string::npos) {
      foundLog = true;
      std::uintmax_t size = std::filesystem::file_size(entry.path());
      TEST_ASSERT(size > 20, "BRT1.br file should have content");
      std::string content = DecompressBrotliFile(entry.path().string());
      TEST_ASSERT(content.find("Monza") != std::string::npos, "File must contain Track name Monza");
      TEST_ASSERT(content.find("0.1.0") != std::string::npos, "File must contain Game version");
      TEST_ASSERT(content.find("45.61389000") != std::string::npos, "File must contain Track Origin Latitude for Monza");
      TEST_ASSERT(content.find("9.28624000") != std::string::npos, "File must contain Track Origin Longitude for Monza");
      break;
    }
  }
  TEST_ASSERT(foundLog, "Collector should have created a .brt1.br file");

  std::filesystem::remove_all(tempLogDir, ec);
}

void TestAcRallySharedMemoryMappingAndReading() {
  std::wstring physMap = L"Local\\acr_pmf_physics";
  std::wstring graphMap = L"Local\\acr_pmf_graphics";
  std::wstring statMap = L"Local\\acr_pmf_static";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory for ACR should initialize");

  SPageFilePhysics physIn{};
  physIn.packetId = 10;
  physIn.speedKmh = 145.0f;
  mock.WritePhysics(physIn);

  SPageFileGraphicEvo graphIn{};
  graphIn.packetId = 20;
  graphIn.status = AC_LIVE;
  strcpy_s(graphIn.driver_name, "RallyDriver");
  strcpy_s(graphIn.car_model, "Lancia Delta HF");
  mock.WriteGraphics(graphIn);

  SPageFileStaticEvo statIn{};
  strcpy_s(statIn.sm_version, "1.0");
  strcpy_s(statIn.track, "RallyStage1");
  strcpy_s(statIn.ac_evo_version, "1.0.0");
  mock.WriteStatic(statIn);

  AceSharedMemoryReader reader;
  reader.SetCustomMapNames(physMap, graphMap, statMap, SimulatorType::AcRally);
  TEST_ASSERT(reader.Connect(), "Reader should connect to ACR mappings");
  TEST_ASSERT(reader.GetSimulatorType() == SimulatorType::AcRally, "Simulator type should be AcRally");
  TEST_ASSERT(reader.GetDefaultLeague() == "acr", "Default league should be acr");
  TEST_ASSERT(reader.GetSimulatorName() == "Assetto Corsa Rally", "Simulator name should match");

  UnifiedStaticInfo statOut;
  TEST_ASSERT(reader.ReadUnifiedStatic(statOut), "Should read unified static");
  TEST_ASSERT(statOut.track == "RallyStage1", "Track should match");

  UnifiedGraphicInfo graphOut;
  TEST_ASSERT(reader.ReadUnifiedGraphic(graphOut), "Should read unified graphic");
  TEST_ASSERT(graphOut.driverName == "RallyDriver", "Driver name should match");
  TEST_ASSERT(graphOut.carModel == "Lancia Delta HF", "Car model should match");

  reader.Disconnect();
  mock.Shutdown();
}

void TestClassicAssettoCorsaLayout() {
  std::wstring physMap = L"Local\\test_classic_ac_phys";
  std::wstring graphMap = L"Local\\test_classic_ac_graph";
  std::wstring statMap = L"Local\\test_classic_ac_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory for Classic AC should initialize");

  SPageFilePhysics physIn{};
  physIn.packetId = 55;
  physIn.speedKmh = 160.0f;
  mock.WritePhysics(physIn);

  ks::SPageFileGraphicClassic graphClassic{};
  graphClassic.packetId = 77;
  graphClassic.status = 2; // AC_LIVE
  graphClassic.session = 0; // Practice
  mock.WriteGraphicsClassic(graphClassic);

  ks::SPageFileStaticClassic statClassic{};
  wcscpy_s(statClassic.smVersion, L"1.7");
  wcscpy_s(statClassic.acVersion, L"1.16.4");
  wcscpy_s(statClassic.track, L"Imola");
  wcscpy_s(statClassic.trackConfiguration, L"GP");
  wcscpy_s(statClassic.playerName, L"ClassicDriver");
  wcscpy_s(statClassic.playerSurname, L"Smith");
  wcscpy_s(statClassic.carModel, L"BMW M3 E30");
  mock.WriteStaticClassic(statClassic);

  AceSharedMemoryReader reader;
  reader.SetCustomMapNames(physMap, graphMap, statMap, SimulatorType::AssettoCorsa);
  TEST_ASSERT(reader.Connect(), "Reader should connect to Classic AC mapping");
  TEST_ASSERT(reader.GetSimulatorType() == SimulatorType::AssettoCorsa, "Simulator type should be AssettoCorsa");
  TEST_ASSERT(reader.GetDefaultLeague() == "ac", "Default league should be ac");
  TEST_ASSERT(reader.GetLayoutFormat() == LayoutFormat::Classic, "Layout should be detected as Classic");

  UnifiedStaticInfo statOut;
  TEST_ASSERT(reader.ReadUnifiedStatic(statOut), "Should read unified static");
  TEST_ASSERT(statOut.track == "Imola", "Track should be Imola");
  TEST_ASSERT(statOut.trackConfiguration == "GP", "Track configuration should be GP");
  TEST_ASSERT(statOut.gameVersion == "1.16.4", "Game version should match");

  UnifiedGraphicInfo graphOut;
  TEST_ASSERT(reader.ReadUnifiedGraphic(graphOut), "Should read unified graphic");
  TEST_ASSERT(graphOut.driverName == "ClassicDriver", "Driver name should match");
  TEST_ASSERT(graphOut.driverSurname == "Smith", "Driver surname should match");
  TEST_ASSERT(graphOut.carModel == "BMW M3 E30", "Car model should match");
  TEST_ASSERT(graphOut.status == 2, "Status should be 2 (live)");

  reader.Disconnect();
  mock.Shutdown();
}

void TestAcRallyTelemetryCollectorSession() {
  std::wstring physMap = L"Local\\test_acr_session_phys";
  std::wstring graphMap = L"Local\\test_acr_session_graph";
  std::wstring statMap = L"Local\\test_acr_session_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory should initialize");

  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\acr_test_logs_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger(tempLogDir + L"\\acr_test.log");

  PluginConfig cfg;
  cfg.simulator = "acr";
  cfg.league = "auto"; // Auto should resolve to "acr"
  cfg.pollingRateHz = 100;
  SinkConfig fSink;
  fSink.type = "file";
  fSink.path = std::filesystem::path(tempLogDir).string();
  fSink.enabled = true;
  cfg.sinks.push_back(fSink);

  auto reader = std::make_shared<AceSharedMemoryReader>();
  reader->SetCustomMapNames(physMap, graphMap, statMap, SimulatorType::AcRally);

  TelemetryCollector collector(reader, cfg, logger, tempLogDir);

  mock.StartSim();
  collector.Start();

  std::this_thread::sleep_for(std::chrono::milliseconds(500));
  TEST_ASSERT(collector.IsSessionActive(), "Collector should detect active ACR session");

  collector.Stop();
  mock.StopSim();
  mock.Shutdown();

  // Verify that generated .brt1.br file contains League acr
  bool foundAcrLog = false;
  for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
    if (entry.path().filename().string().find(".brt1.br") != std::string::npos) {
      foundAcrLog = true;
      std::string content = DecompressBrotliFile(entry.path().string());
      TEST_ASSERT(content.find("acr") != std::string::npos, "File must contain League acr");
      TEST_ASSERT(content.find("Monza") != std::string::npos, "File must contain Track name Monza");
      break;
    }
  }
  TEST_ASSERT(foundAcrLog, "Collector should have created a .brt1.br file for ACR");

  std::filesystem::remove_all(tempLogDir, ec);
}

void TestTelemetryCollectorTrackConfiguration() {
  std::wstring physMap = L"Local\\test_tc_trackcfg_phys";
  std::wstring graphMap = L"Local\\test_tc_trackcfg_graph";
  std::wstring statMap = L"Local\\test_tc_trackcfg_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory should initialize");

  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\trackcfg_test_logs_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger(tempLogDir + L"\\trackcfg_test.log");

  PluginConfig cfg;
  cfg.simulator = "ace";
  cfg.pollingRateHz = 100;
  SinkConfig fSink;
  fSink.type = "file";
  fSink.path = std::filesystem::path(tempLogDir).string();
  fSink.enabled = true;
  cfg.sinks.push_back(fSink);

  auto reader = std::make_shared<AceSharedMemoryReader>();
  reader->SetCustomMapNames(physMap, graphMap, statMap, SimulatorType::AceEvo);

  TelemetryCollector collector(reader, cfg, logger, tempLogDir);

  SPageFileStaticEvo stat{};
  strcpy_s(stat.sm_version, "1.0");
  strcpy_s(stat.track, "Fuji Speedway");
  strcpy_s(stat.track_configuration, "GP Short");
  strcpy_s(stat.session_name, "Practice");
  strcpy_s(stat.ac_evo_version, "0.1.0");
  mock.WriteStatic(stat);

  SPageFileGraphicEvo graph{};
  graph.status = AC_LIVE;
  strcpy_s(graph.driver_name, "MockDriver");
  strcpy_s(graph.car_model, "Ferrari 296 GT3");
  graph.packetId = 1;
  mock.WriteGraphics(graph);

  SPageFilePhysics phys{};
  phys.packetId = 1;
  phys.gear = 2;
  phys.speedKmh = 100.0f;
  mock.WritePhysics(phys);

  collector.Start();

  std::this_thread::sleep_for(std::chrono::milliseconds(500));
  TEST_ASSERT(collector.IsSessionActive(), "Collector should start session for Fuji");

  collector.Stop();
  mock.Shutdown();

  bool foundFujiLog = false;
  for (const auto& entry : std::filesystem::directory_iterator(tempLogDir)) {
    if (entry.path().filename().string().find(".brt1.br") != std::string::npos) {
      foundFujiLog = true;
      std::string content = DecompressBrotliFile(entry.path().string());
      TEST_ASSERT(content.find("Fuji Speedway GP Short") != std::string::npos, "File must contain Track name Fuji Speedway GP Short");
      TEST_ASSERT(content.find("GP Short") != std::string::npos, "File must contain Track configuration GP Short");
      break;
    }
  }
  TEST_ASSERT(foundFujiLog, "Collector should have created a .brt1.br file for Fuji");

  std::filesystem::remove_all(tempLogDir, ec);
}

void TestSafeQueue() {
  auto queue = std::make_shared<SafeQueue<int>>(10);

  auto reader1 = queue->reader();
  auto reader2 = queue->reader();

  // Push items
  for (int i = 0; i < 5; ++i) {
    queue->Push(i * 10);
  }

  TEST_ASSERT(queue->Size() == 5, "Queue size should be 5");

  // Reader 1 reads 5 items
  for (int i = 0; i < 5; ++i) {
    int val = 0;
    TEST_ASSERT(reader1.Pop(val), "Reader 1 should pop");
    TEST_ASSERT(val == i * 10, "Reader 1 value mismatch");
  }

  // Reader 2 hasn't read, so items should still be in queue
  TEST_ASSERT(queue->Size() == 5, "Items retained because reader 2 hasn't consumed them");

  // Reader 2 reads 5 items
  for (int i = 0; i < 5; ++i) {
    int val = 0;
    TEST_ASSERT(reader2.Pop(val), "Reader 2 should pop");
    TEST_ASSERT(val == i * 10, "Reader 2 value mismatch");
  }

  // Automatic pruning: now that both readers have consumed all items, queue buffer size should be 0!
  TEST_ASSERT(queue->Size() == 0, "Pruning should drop all items consumed by both readers");

  // Test capacity bound and dropping oldest
  auto queueBounded = std::make_shared<SafeQueue<int>>(5);
  auto slowReader = queueBounded->reader();

  for (int i = 0; i < 12; ++i) {
    queueBounded->Push(i);
  }

  TEST_ASSERT(queueBounded->Size() == 5, "Bounded queue size should not exceed capacity");
  TEST_ASSERT(queueBounded->DroppedCount() == 7, "Bounded queue should have dropped 7 items");

  // Slow reader should read the 5 retained items (7..11) without error
  int lastVal = -1;
  while (slowReader.TryPop(lastVal)) {}
  TEST_ASSERT(lastVal == 11, "Slow reader should have read newest item 11");
}

void TestRetryBackoff() {
  RetryBackoff backoff(std::chrono::seconds(60), 6);
  auto t0 = std::chrono::steady_clock::now();

  TEST_ASSERT(backoff.CanAttempt(t0), "First attempt should be allowed immediately");
  backoff.RecordAttempt(t0);

  // Attempt 1 backoff: 2^1 = 2 seconds
  TEST_ASSERT(!backoff.CanAttempt(t0 + std::chrono::seconds(1)), "Should not allow retry after 1s");
  TEST_ASSERT(backoff.CanAttempt(t0 + std::chrono::seconds(2)), "Should allow retry after 2s");

  backoff.RecordAttempt(t0 + std::chrono::seconds(2));
  // Attempt 2 backoff: 2^2 = 4 seconds
  TEST_ASSERT(!backoff.CanAttempt(t0 + std::chrono::seconds(5)), "Should not allow retry before 4s backoff");
  TEST_ASSERT(backoff.CanAttempt(t0 + std::chrono::seconds(6)), "Should allow retry after 4s backoff");

  // Reset clears history
  backoff.Reset();
  TEST_ASSERT(backoff.CanAttempt(t0 + std::chrono::seconds(3)), "Reset should allow immediate attempt");
}

void TestSanitizeFilename() {
  std::string clean = SanitizeFilename("Max_Verstappen");
  TEST_ASSERT(clean == "Max_Verstappen", "Alphanumeric and underscores should remain");

  std::string illegal = SanitizeFilename("Driver: *?\"<>| Name");
  TEST_ASSERT(illegal.find(':') == std::string::npos, "Colon should be stripped");
  TEST_ASSERT(illegal.find('*') == std::string::npos, "Asterisk should be stripped");
  TEST_ASSERT(illegal.find('?') == std::string::npos, "Question mark should be stripped");
  TEST_ASSERT(illegal.find('"') == std::string::npos, "Quote should be stripped");

  // UTF-8 multi-byte characters should be preserved
  std::string utf8Name = "Алексей";
  std::string sanitizedUtf8 = SanitizeFilename(utf8Name);
  TEST_ASSERT(sanitizedUtf8 == utf8Name, "Unicode Cyrillic should be preserved in filenames");
}

void TestSessionStateTransitions() {
  std::wstring physMap = L"Local\\test_states_phys";
  std::wstring graphMap = L"Local\\test_states_graph";
  std::wstring statMap = L"Local\\test_states_stat";

  MockSharedMemory mock(physMap, graphMap, statMap);
  TEST_ASSERT(mock.Initialize(), "MockSharedMemory should initialize");

  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\state_test_logs_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger(tempLogDir + L"\\state_test.log");

  PluginConfig cfg;
  cfg.pollingRateHz = 100;

  auto reader = std::make_shared<AceSharedMemoryReader>();
  reader->SetCustomMapNames(physMap, graphMap, statMap);

  TelemetryCollector collector(reader, cfg, logger, tempLogDir);

  // 1. Initial state: simulator off (AC_OFF = 0) with advancing physics packets
  SPageFileStaticEvo stat{};
  strcpy_s(stat.track, "Spa");
  strcpy_s(stat.session_name, "Practice");
  mock.WriteStatic(stat);

  SPageFileGraphicEvo graph{};
  graph.status = AC_OFF; // 0
  graph.packetId = 1;
  strcpy_s(graph.car_model, "Ferrari 296 GT3");
  mock.WriteGraphics(graph);

  SPageFilePhysics phys{};
  phys.packetId = 1;
  mock.WritePhysics(phys);

  collector.Start();

  // Simulate advancing physics packets in background while AC_OFF (like launcher / main menu)
  for (int p = 2; p <= 10; ++p) {
    phys.packetId = p;
    mock.WritePhysics(phys);
    std::this_thread::sleep_for(std::chrono::milliseconds(5));
  }
  TEST_ASSERT(!collector.IsSessionActive(), "AC_OFF with advancing packets must not start a session");

  // 2. Replay (AC_REPLAY = 1) should NOT start a telemetry session
  graph.status = AC_REPLAY; // 1
  graph.packetId = 11;
  phys.packetId = 11;
  mock.WriteGraphics(graph);
  mock.WritePhysics(phys);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(!collector.IsSessionActive(), "AC_REPLAY should not start a telemetry session");

  // 3. AC_LIVE but before track is selected (empty track) should NOT start session
  graph.status = AC_LIVE; // 2
  stat.track[0] = '\0';
  mock.WriteStatic(stat);
  graph.packetId = 12;
  phys.packetId = 12;
  mock.WriteGraphics(graph);
  mock.WritePhysics(phys);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(!collector.IsSessionActive(), "AC_LIVE without selected track must not start a session");

  // 4. AC_LIVE but before car is selected (empty car model) should NOT start session
  strcpy_s(stat.track, "Spa");
  mock.WriteStatic(stat);
  graph.car_model[0] = '\0';
  graph.packetId = 13;
  phys.packetId = 13;
  mock.WriteGraphics(graph);
  mock.WritePhysics(phys);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(!collector.IsSessionActive(), "AC_LIVE without selected car must not start a session");

  // 5. Live driving (AC_LIVE = 2) with valid track and car starts session
  strcpy_s(graph.car_model, "Ferrari 296 GT3");
  graph.status = AC_LIVE; // 2
  graph.packetId = 14;
  phys.packetId = 14;
  mock.WriteGraphics(graph);
  mock.WritePhysics(phys);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(collector.IsSessionActive(), "AC_LIVE with track and car should start a telemetry session");
  TEST_ASSERT(collector.GetSessionState() == SessionState::Live, "Session state should be Live");

  // 6. Pausing (AC_PAUSE = 3) transitions to Paused and keeps session active (does NOT close file)
  graph.status = AC_PAUSE; // 3
  mock.WriteGraphics(graph);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(collector.IsSessionActive(), "Pausing should keep the session active");
  TEST_ASSERT(collector.GetSessionState() == SessionState::Paused, "Session state should be Paused");

  // 7. Resume from pause (AC_LIVE = 2) transitions back to Live seamlessly
  graph.status = AC_LIVE; // 2
  graph.packetId = 15;
  phys.packetId = 15;
  mock.WriteGraphics(graph);
  mock.WritePhysics(phys);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(collector.IsSessionActive(), "Session should remain active after resume");
  TEST_ASSERT(collector.GetSessionState() == SessionState::Live, "Session state should return to Live");

  // 8. Leaving session (AC_OFF = 0) cleanly ends the session
  graph.status = AC_OFF; // 0
  mock.WriteGraphics(graph);
  std::this_thread::sleep_for(std::chrono::milliseconds(50));
  TEST_ASSERT(!collector.IsSessionActive(), "Leaving track should end the session");
  TEST_ASSERT(collector.GetSessionState() == SessionState::Idle, "Session state should be Idle");

  collector.Stop();
  mock.Shutdown();
  std::filesystem::remove_all(tempLogDir, ec);
}

void TestBrt1Protocol() {
  auto channels = GetBrBrDaemonBrt1Channels();
  TEST_ASSERT(channels.size() == 62, "brbrdaemon must have 62 channels (including Handbrake)");

  Brt1StreamEncoder encoder(channels);
  std::string magic = encoder.EncodeMagicChunk();
  TEST_ASSERT(magic.size() == 7, "Magic chunk must be 7 bytes");
  TEST_ASSERT(magic[2] == static_cast<char>(Brt1ChunkType::Magic), "Magic chunk type should be 0x01");
  TEST_ASSERT(magic.substr(3, 4) == "BRT1", "Magic payload should be BRT1");

  Brt1SessionMetadata meta;
  meta.trackName = ""; // test fallback
  meta.className = ""; // test fallback
  std::string metaChunk = encoder.EncodeMetadataChunk(meta);
  TEST_ASSERT(metaChunk.size() > 3, "Metadata chunk should have payload");
  TEST_ASSERT(metaChunk[2] == static_cast<char>(Brt1ChunkType::MetadataJson), "Metadata chunk type should be 0x02");
  TEST_ASSERT(metaChunk.find("\"Class\":\"Unknown Class\"") != std::string::npos, "Metadata should fallback Class");
  TEST_ASSERT(metaChunk.find("\"Track name\":\"Unknown Track\"") != std::string::npos, "Metadata should fallback Track name");
  TEST_ASSERT(metaChunk.find("\"track_name\"") == std::string::npos, "Metadata must not duplicate snake_case track_name");
  TEST_ASSERT(metaChunk.find("\"driver_name\"") == std::string::npos, "Metadata must not duplicate snake_case driver_name");

  std::vector<double> sample1(62, 0.0);
  sample1[0] = 1000.0; // Time
  sample1[11] = 50.0;  // Handbrake
  sample1[13] = std::numeric_limits<double>::quiet_NaN(); // Toe FL

  std::string chunk1 = encoder.EncodeSample(sample1);
  TEST_ASSERT(chunk1[2] == static_cast<char>(Brt1ChunkType::Baseline), "First sample should be baseline chunk");

  std::vector<double> sample2 = sample1;
  sample2[0] = 1000.02; // +20ms delta -> 20 ticks at scale 0.001
  sample2[11] = 55.0;   // +5.0 delta -> 50 ticks at scale 0.1
  std::string chunk2 = encoder.EncodeSample(sample2);
  TEST_ASSERT(chunk2[2] == static_cast<char>(Brt1ChunkType::Delta), "Second sample should be delta chunk");

  // Single Source of Truth validation:
  // CSV header columns generated from GetBrBrDaemonBrt1Channels() must match channel names exactly
  std::string csvHeaders = GetBrBrDaemonCsvHeaders();
  TEST_ASSERT(!csvHeaders.empty() && csvHeaders.back() == '\n', "CSV headers must end with newline");
  std::string headersTrimmed = csvHeaders.substr(0, csvHeaders.size() - 1);
  std::stringstream ss(headersTrimmed);
  std::string item;
  size_t idx = 0;
  while (std::getline(ss, item, ',')) {
    TEST_ASSERT(idx < channels.size(), "Too many columns in CSV header");
    TEST_ASSERT(item == channels[idx].name, "CSV header column name mismatch");
    idx++;
  }
  TEST_ASSERT(idx == channels.size(), "CSV header column count must match channel count");
}

void TestFileSinkBrotliBrt1() {
  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\filesink_brotli_test_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);

  Logger logger(tempLogDir + L"\\test.log");

  Sink::SessionMetadata meta;
  meta.trackName = "Monza";
  meta.driverName = "Alice";
  meta.date = "2026-11-05";
  meta.time = "22:00:00";

  auto now = std::chrono::system_clock::now();
  {
    FileSink sink(tempLogDir, logger);
    sink(Sink::StartSession{now, "Alice_Car_Monza_Practice", meta});

    std::vector<double> sample1(62, 0.0);
    sample1[0] = 1778423400.0; // Time
    sample1[1] = 10.0;          // Speed
    sink(Sink::Line{"", false, sample1});

    std::vector<double> sample2 = sample1;
    sample2[0] += 0.01;
    sample2[1] += 0.5;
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
  TEST_ASSERT(!generatedFile.empty(), "FileSink should have produced a .brt1.br file");

  std::string decompressed = DecompressBrotliFile(generatedFile);
  TEST_ASSERT(!decompressed.empty(), "Decompressed data should not be empty");

  Brt1StreamDecoder decoder;
  decoder.Feed(decompressed);
  std::unordered_map<std::string, double> record;
  std::string err;

  TEST_ASSERT(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MagicReceived, "Magic chunk check");
  TEST_ASSERT(decoder.Step(record, err) == Brt1StreamDecoder::StepResult::MetadataReceived, "Metadata chunk check");
  TEST_ASSERT(decoder.GetMetadata().trackName == "Monza", "Metadata track should be Monza");
  TEST_ASSERT(decoder.GetMetadata().driverName == "Alice", "Metadata driver should be Alice");

  std::filesystem::remove_all(tempLogDir, ec);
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
  TEST_ASSERT(IsLocalhostAddress("http://127.0.0.1:18922"), "127.0.0.1 with scheme must be localhost");
  TEST_ASSERT(IsLocalhostAddress("http://localhost:18922"), "localhost with scheme must be localhost");
  TEST_ASSERT(IsLocalhostAddress("http://[::1]:18922"), "::1 with scheme must be localhost");
  TEST_ASSERT(IsLocalhostAddress("127.0.0.1:18922/api/upload/stream"), "127.0.0.1 without scheme must be localhost");
  TEST_ASSERT(IsLocalhostAddress("HTTP://LOCALHOST:8080"), "Case-insensitive localhost must be localhost");
  TEST_ASSERT(!IsLocalhostAddress("https://brbrdb.brbrkitten.com"), "Remote HTTPS server must not be localhost");
  TEST_ASSERT(!IsLocalhostAddress("http://example.com:8080"), "Remote HTTP server must not be localhost");
  TEST_ASSERT(!IsLocalhostAddress(""), "Empty address must not be localhost");

  Logger logger(L"");
  std::atomic<int> activeUploads{0};

  HttpSink remoteSink("https://brbrdb.brbrkitten.com", "", logger, activeUploads);
  TEST_ASSERT(remoteSink.GetFlushInterval() == std::chrono::milliseconds(50),
              "Remote HttpSink default flush interval must be 50ms");

  HttpSink localIpSink("http://127.0.0.1:18922", "", logger, activeUploads);
  TEST_ASSERT(localIpSink.GetFlushInterval() == std::chrono::milliseconds(10),
              "127.0.0.1 HttpSink default flush interval must be 10ms");

  HttpSink localNameSink("http://localhost:18922", "", logger, activeUploads);
  TEST_ASSERT(localNameSink.GetFlushInterval() == std::chrono::milliseconds(10),
              "localhost HttpSink default flush interval must be 10ms");

  HttpSink localV6Sink("http://[::1]:18922", "", logger, activeUploads);
  TEST_ASSERT(localV6Sink.GetFlushInterval() == std::chrono::milliseconds(10),
              "IPv6 ::1 HttpSink default flush interval must be 10ms");

  HttpSinkOptions opts;
  opts.flushInterval = std::chrono::milliseconds(50);
  HttpSink explicitOptsSink("http://127.0.0.1:18922", "", logger, activeUploads, opts);
  TEST_ASSERT(explicitOptsSink.GetFlushInterval() == std::chrono::milliseconds(50),
              "Explicit HttpSinkOptions flushInterval must override localhost default");

  HttpSink legacyCtorSink("http://127.0.0.1:18922", "", logger, activeUploads,
                          std::chrono::minutes(10), std::chrono::minutes(10), 8,
                          std::chrono::seconds(60), 3);
  TEST_ASSERT(legacyCtorSink.GetFlushInterval() == std::chrono::milliseconds(10),
              "9-arg constructor must still apply 10ms localhost default");
}

void TestHttpSinkBrotliStreamingAndBuffering() {
  LoopbackBrotliHttpServer server;
  Logger logger(L"");
  std::atomic<int> activeUploads{0};

  Sink::SessionMetadata meta;
  meta.trackName = "Monza";
  meta.driverName = "BrotliTester";
  meta.date = "2026-12-17";
  meta.time = "09:40:00";

  std::vector<double> baseSample(62, 0.0);
  baseSample[0] = 1778423400.0; // Time
  baseSample[1] = 25.0;         // x

  auto queue = std::make_shared<SafeQueue<Sink::Message>>();
  {
    HttpSinkOptions opts;
    opts.bufferDuration = std::chrono::minutes(10);
    opts.maxEndSessionRetries = 3;
    opts.flushInterval = std::chrono::milliseconds(50);
    auto httpSink = std::make_unique<HttpSink>(server.BaseUrl(), "test_key", logger, activeUploads, opts);
    SinkWorker worker(std::move(httpSink), queue->reader());

    queue->Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});

    for (int i = 0; i < 3; ++i) {
      auto s = baseSample;
      s[0] += i * 0.01;
      s[1] += i * 0.5;
      queue->Push(Sink::Line{"", false, s});
    }

    TEST_ASSERT(server.WaitForDecodedSamples(0, 3, std::chrono::milliseconds(1500)),
                "Idle 50ms timeout must flush burst samples before EndSession");

    auto midSnap = server.SnapshotRequests();
    TEST_ASSERT(midSnap.size() == 1, "Expected 1 HTTP request");
    TEST_ASSERT(midSnap[0].headers["content-encoding"] == "br", "Content-Encoding: br header required");
    TEST_ASSERT(midSnap[0].magicSeen, "Magic chunk must be decoded immediately");
    TEST_ASSERT(!midSnap[0].eosSeen, "EOS must not be seen before EndSession");
    TEST_ASSERT(midSnap[0].httpChunkCount <= 2, "Burst samples must be coalesced into <= 2 chunks");

    for (int i = 3; i < 13; ++i) {
      std::this_thread::sleep_for(std::chrono::milliseconds(15));
      auto s = baseSample;
      s[0] += i * 0.01;
      s[1] += i * 0.5;
      queue->Push(Sink::Line{"", false, s});
    }

    TEST_ASSERT(server.WaitForDecodedSamples(0, 13, std::chrono::milliseconds(1500)),
                "All 13 samples must arrive incrementally before EndSession");

    auto preEndSnap = server.SnapshotRequests();
    TEST_ASSERT(preEndSnap[0].decodedSamples.size() == 13, "Expected 13 decoded samples before EndSession");
    TEST_ASSERT(!preEndSnap[0].eosSeen, "EOS must not be seen before EndSession");
    TEST_ASSERT(preEndSnap[0].httpChunkCount < 10, "50ms buffering must coalesce 13 samples into < 10 chunks");

    queue->Push(Sink::EndSession{});
    queue->SignalShutdown();
  }

  TEST_ASSERT(server.WaitForCompletedRequests(1, std::chrono::milliseconds(2000)),
              "HTTP request must complete cleanly");
  auto reqs = server.SnapshotRequests();
  TEST_ASSERT(reqs.size() == 1, "Expected 1 completed HTTP request");
  TEST_ASSERT(reqs[0].headers["content-encoding"] == "br", "Content-Encoding: br header check");
  TEST_ASSERT(reqs[0].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS,
              "Brotli stream must finish with BROTLI_DECODER_RESULT_SUCCESS");
  TEST_ASSERT(reqs[0].eosSeen, "EOS chunk must be decoded");
  TEST_ASSERT(reqs[0].brt1Error.empty(), "No BRT1 decoder errors expected");
  TEST_ASSERT(reqs[0].metadata.trackName == "Monza", "Metadata trackName mismatch");
  TEST_ASSERT(reqs[0].metadata.driverName == "BrotliTester", "Metadata driverName mismatch");
  TEST_ASSERT(reqs[0].decodedSamples.size() == 13, "All 13 samples must be present");
  for (size_t i = 0; i < 13; ++i) {
    TEST_ASSERT(std::abs(reqs[0].decodedSamples[i]["x"] - (25.0 + i * 0.5)) < 1e-3,
                "Decoded x sample mismatch");
  }
}

void TestHttpSinkBrotliRolloverAndRetry() {
  // Part A: Proactive rollover produces two independent valid Brotli streams
  {
    LoopbackBrotliHttpServer server;
    Logger logger(L"");
    std::atomic<int> activeUploads{0};

    Sink::SessionMetadata meta;
    meta.trackName = "Spa";
    meta.driverName = "RolloverTester";

    std::vector<double> baseSample(62, 0.0);
    baseSample[0] = 1778423400.0;
    baseSample[1] = 1.0;

    auto queue = std::make_shared<SafeQueue<Sink::Message>>();
    {
      HttpSinkOptions opts;
      opts.bufferDuration = std::chrono::minutes(10);
      opts.maxConnectionDuration = std::chrono::seconds(1);
      opts.maxEndSessionRetries = 3;
      opts.flushInterval = std::chrono::milliseconds(20);
      auto httpSink = std::make_unique<HttpSink>(server.BaseUrl(), "key1", logger, activeUploads, opts);
      SinkWorker worker(std::move(httpSink), queue->reader());

      queue->Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});
      for (int i = 0; i < 3; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i;
        queue->Push(Sink::Line{"", false, s});
      }
      TEST_ASSERT(server.WaitForDecodedSamples(0, 3, std::chrono::milliseconds(1500)),
                  "First rollover segment samples must arrive");

      std::this_thread::sleep_for(std::chrono::milliseconds(1100));

      for (int i = 3; i < 6; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i;
        queue->Push(Sink::Line{"", false, s});
      }
      queue->Push(Sink::EndSession{});
      queue->SignalShutdown();
    }

    TEST_ASSERT(server.WaitForCompletedRequests(2, std::chrono::milliseconds(2000)),
                "Expected 2 HTTP requests across rollover");
    auto reqs = server.SnapshotRequests();
    TEST_ASSERT(reqs.size() == 2, "Rollover must produce 2 requests");
    for (size_t r = 0; r < 2; ++r) {
      TEST_ASSERT(reqs[r].headers["content-encoding"] == "br", "Rollover segment must use br");
      TEST_ASSERT(reqs[r].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS,
                  "Each rollover segment must be a complete valid Brotli stream");
      TEST_ASSERT(reqs[r].magicSeen, "Each rollover segment must have BRT1 magic");
      TEST_ASSERT(reqs[r].eosSeen, "Each rollover segment must have EOS");
      TEST_ASSERT(reqs[r].brt1Error.empty(), "No BRT1 errors expected across rollover");
    }
    TEST_ASSERT(reqs[0].decodedSamples.size() == 3, "First segment must have 3 samples");
    TEST_ASSERT(reqs[1].decodedSamples.size() == 3, "Second segment must have 3 samples");
    TEST_ASSERT(std::abs(reqs[1].decodedSamples[0]["x"] - 4.0) < 1e-3,
                "Second segment first sample mismatch");
    TEST_ASSERT(std::abs(reqs[1].decodedSamples[2]["x"] - 6.0) < 1e-3,
                "Second segment last sample mismatch");
  }

  // Part B: EndSession retry on HTTP 500 produces a complete valid Brotli stream on retry
  {
    LoopbackBrotliHttpServer server({{0, 500}});
    Logger logger(L"");
    std::atomic<int> activeUploads{0};

    Sink::SessionMetadata meta;
    meta.trackName = "Imola";
    meta.driverName = "RetryTester";

    std::vector<double> baseSample(62, 0.0);
    baseSample[0] = 1778423400.0;
    baseSample[1] = 100.0;

    auto queue = std::make_shared<SafeQueue<Sink::Message>>();
    {
      HttpSinkOptions opts;
      opts.bufferDuration = std::chrono::minutes(10);
      opts.maxEndSessionRetries = 2;
      opts.flushInterval = std::chrono::milliseconds(20);
      auto httpSink = std::make_unique<HttpSink>(server.BaseUrl(), "key2", logger, activeUploads, opts);
      SinkWorker worker(std::move(httpSink), queue->reader());

      queue->Push(Sink::StartSession{std::chrono::system_clock::now(), "Tester", meta});
      for (int i = 0; i < 3; ++i) {
        auto s = baseSample;
        s[0] += i * 0.01;
        s[1] += i * 2.0;
        queue->Push(Sink::Line{"", false, s});
      }
      queue->Push(Sink::EndSession{});
      queue->SignalShutdown();
    }

    TEST_ASSERT(server.WaitForCompletedRequests(2, std::chrono::milliseconds(5000)),
                "Expected retry upload after HTTP 500");
    auto reqs = server.SnapshotRequests();
    TEST_ASSERT(reqs.size() == 2, "Expected initial failed request + 1 retry request");
    TEST_ASSERT(reqs[1].headers["content-encoding"] == "br", "Retry must use br");
    TEST_ASSERT(reqs[1].lastBrotliResult == BROTLI_DECODER_RESULT_SUCCESS,
                "Retry must be a complete valid Brotli stream");
    TEST_ASSERT(reqs[1].magicSeen, "Retry must include magic chunk");
    TEST_ASSERT(reqs[1].eosSeen, "Retry must include EOS chunk");
    TEST_ASSERT(reqs[1].brt1Error.empty(), "No BRT1 errors expected on retry");
    TEST_ASSERT(reqs[1].decodedSamples.size() == 3, "Retry must replay all 3 samples");
    TEST_ASSERT(std::abs(reqs[1].decodedSamples[0]["x"] - 100.0) < 1e-3,
                "Retry first sample mismatch");
    TEST_ASSERT(std::abs(reqs[1].decodedSamples[2]["x"] - 104.0) < 1e-3,
                "Retry last sample mismatch");
  }
}

void TestCommandSinkSignalling() {
  std::wstring tempLogDir = std::filesystem::temp_directory_path().wstring() + L"\\cmdsink_test_" +
                            std::to_wstring(std::chrono::system_clock::now().time_since_epoch().count());
  std::error_code ec;
  std::filesystem::create_directories(tempLogDir, ec);
  Logger logger(tempLogDir + L"\\cmd.log");

  Sink::SessionMetadata meta;
  meta.trackName = "Monza GP";
  meta.date = "2026-11-11";
  meta.time = "18:30:00";
  meta.driverName = "NeuroDriver";
  meta.league = "acevo";
  meta.className = "GT3";
  meta.sessionName = "Qualifying";
  meta.sessionId = "sess-123";
  meta.kartNumber = "42";

  auto startTp = std::chrono::system_clock::from_time_t(1770000000);
  std::string payload = CommandSink::BuildPayloadJson(
      "active", startTp, "NeuroDriver_GT3_Monza", meta, "https://brbrdb.brbrkitten.com", "api_key_xyz");

  TEST_ASSERT(payload.find("\"state\":\"active\"") != std::string::npos, "Payload must contain state active");
  TEST_ASSERT(payload.find("\"Track name\":\"Monza GP\"") != std::string::npos, "Payload must contain Track name");
  TEST_ASSERT(payload.find("\"Driver name\":\"NeuroDriver\"") != std::string::npos, "Payload must contain Driver name");
  TEST_ASSERT(payload.find("\"Session ID\":\"sess-123\"") != std::string::npos, "Payload must contain Session ID");
  TEST_ASSERT(payload.find("\"kart_number\":\"42\"") != std::string::npos, "Payload must contain kart_number");
  TEST_ASSERT(payload.find("\"track_name\"") == std::string::npos, "Payload must not duplicate snake_case track_name");
  TEST_ASSERT(payload.find("\"api_key\":\"api_key_xyz\"") != std::string::npos, "Payload must contain upload_target api_key");
  TEST_ASSERT(payload.find("\"upload_targets\"") != std::string::npos, "Payload must contain upload_targets");

  std::vector<UploadTargetInfo> multiTargets = {
      {"https://brbrdb.brbrkitten.com", "api_key_xyz", 5, 10},
      {"http://127.0.0.1:18922", "", 0, 0},
  };
  std::string multiPayload = CommandSink::BuildPayloadJson(
      "active", startTp, "NeuroDriver_GT3_Monza", meta, multiTargets);
  TEST_ASSERT(multiPayload.find("\"server_address\":\"https://brbrdb.brbrkitten.com\"") != std::string::npos,
              "Payload must preserve primary server_address");
  TEST_ASSERT(multiPayload.find("\"http://127.0.0.1:18922\"") != std::string::npos,
              "Payload must contain secondary local target");
  TEST_ASSERT(multiPayload.find("\"max_retries\":0") != std::string::npos,
              "Payload must include per-target max_retries");
  TEST_ASSERT(multiPayload.find("\"buffer_duration_minutes\":0") != std::string::npos,
              "Payload must include per-target buffer_duration_minutes");

  // Also verify CommandSink against an unreachable local port does not block or throw
  {
    CommandSink sink("http://127.0.0.1:18999", "https://brbrdb.brbrkitten.com", "api_key_xyz",
                     logger, std::chrono::milliseconds(10));
    sink(Sink::StartSession{startTp, "tag", meta});
    sink(Sink::Line{"header", true, {}});
    sink(Sink::Line{"", false, {0.0, 1.0}});
    sink(Sink::EndSession{});
  }

  std::filesystem::remove_all(tempLogDir, ec);
}

int main() {
  std::cout << "==================================================\n";
  std::cout << "Running Assetto Corsa / Evo / Rally Unit Tests...\n";
  std::cout << "==================================================\n";

  RUN_TEST(TestSafeQueue);
  RUN_TEST(TestRetryBackoff);
  RUN_TEST(TestSanitizeFilename);
  RUN_TEST(TestParseServerAddress);
  RUN_TEST(TestConfigSerialization);
  RUN_TEST(TestDefaultConfig);
  RUN_TEST(TestSharedMemoryMappingAndReading);
  RUN_TEST(TestAcRallySharedMemoryMappingAndReading);
  RUN_TEST(TestClassicAssettoCorsaLayout);
  RUN_TEST(TestFormatTelemetryLine);
  RUN_TEST(TestBrt1Protocol);
  RUN_TEST(TestFileSinkBrotliBrt1);
  RUN_TEST(TestHttpSinkFlushIntervalDefaults);
  RUN_TEST(TestHttpSinkBrotliStreamingAndBuffering);
  RUN_TEST(TestHttpSinkBrotliRolloverAndRetry);
  RUN_TEST(TestCommandSinkSignalling);
  RUN_TEST(TestSessionStateTransitions);
  RUN_TEST(TestTelemetryCollectorWithMockSim);
  RUN_TEST(TestAcRallyTelemetryCollectorSession);
  RUN_TEST(TestTelemetryCollectorTrackConfiguration);

  std::cout << "==================================================\n";
  std::cout << "Tests run: " << g_testsRun << ", Failed: " << g_testsFailed << "\n";
  std::cout << "==================================================\n";

  return g_testsFailed == 0 ? 0 : 1;
}
