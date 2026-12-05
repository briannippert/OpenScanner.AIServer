// parakeet-server: a minimal HTTP server for NVIDIA Parakeet models in whisper.cpp.
//
// It speaks the subset of whisper-server's interface that OpenScanner.AIServer's
// WhisperServerPool uses, so the pool can run Parakeet models exactly like Whisper ones:
//
//   parakeet-server --model FILE [--host 127.0.0.1] [--port 8080] [-t N] [-ng] [-dev N]
//
//   GET  /health     200 {"status":"ok"} once the model is loaded
//   POST /inference  multipart form with "file" (wav/mp3/flac/ogg); other fields such as
//                    prompt, language or temperature are accepted and ignored.
//                    200 {"text":"..."}
//
// Like whisper-server, one process holds one model and runs one inference at a time.
// Built inside the whisper.cpp tree by scripts/build_whisper.sh.

#include "common-whisper.h"
#include "ggml-backend.h"
#include "parakeet.h"
#include "httplib.h"
#include "json.hpp"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

using json = nlohmann::ordered_json;

namespace {

struct server_params {
    std::string model;
    std::string host = "127.0.0.1";
    int port = 8080;
    int n_threads = std::min(4, (int) std::thread::hardware_concurrency());
    bool use_gpu = true;
    int gpu_device = 0;
};

void print_usage(const char * argv0) {
    fprintf(stderr,
        "usage: %s --model FILE [options]\n\n"
        "options:\n"
        "  -m,   --model FILE   model path (required)\n"
        "        --host HOST    address to listen on (default 127.0.0.1)\n"
        "        --port N       port to listen on (default 8080)\n"
        "  -t N, --threads N    threads used for inference\n"
        "  -ng,  --no-gpu       disable GPU\n"
        "  -dev N, --device N   GPU device to use (default 0)\n",
        argv0);
}

bool parse_args(int argc, char ** argv, server_params & params) {
    for (int i = 1; i < argc; i++) {
        const std::string arg = argv[i];
        auto next = [&]() -> const char * {
            if (i + 1 >= argc) {
                fprintf(stderr, "error: %s needs a value\n", arg.c_str());
                exit(2);
            }
            return argv[++i];
        };
        try {
            if (arg == "-h" || arg == "--help")            { print_usage(argv[0]); exit(0); }
            else if (arg == "-m" || arg == "--model")      { params.model = next(); }
            else if (arg == "--host")                      { params.host = next(); }
            else if (arg == "--port")                      { params.port = std::stoi(next()); }
            else if (arg == "-t" || arg == "--threads")    { params.n_threads = std::stoi(next()); }
            else if (arg == "-ng" || arg == "--no-gpu")    { params.use_gpu = false; }
            else if (arg == "-dev" || arg == "--device")   { params.gpu_device = std::stoi(next()); }
            else {
                fprintf(stderr, "error: unknown argument: %s\n", arg.c_str());
                print_usage(argv[0]);
                return false;
            }
        } catch (const std::exception &) {
            fprintf(stderr, "error: invalid value for %s\n", arg.c_str());
            return false;
        }
    }
    if (params.model.empty()) {
        fprintf(stderr, "error: --model is required\n");
        print_usage(argv[0]);
        return false;
    }
    if (params.n_threads < 1) params.n_threads = 1;
    return true;
}

void send_error(httplib::Response & res, int status, const std::string & message) {
    res.status = status;
    res.set_content(json{{"error", message}}.dump(), "application/json");
}

std::string trim(const std::string & s) {
    const auto start = s.find_first_not_of(" \t\r\n");
    if (start == std::string::npos) return "";
    const auto end = s.find_last_not_of(" \t\r\n");
    return s.substr(start, end - start + 1);
}

} // namespace

int main(int argc, char ** argv) {
    ggml_backend_load_all();

    server_params params;
    if (!parse_args(argc, argv, params)) return 2;

    parakeet_context_params ctx_params = parakeet_context_default_params();
    ctx_params.use_gpu = params.use_gpu;
    ctx_params.gpu_device = params.gpu_device;

    fprintf(stderr, "Loading Parakeet model from: %s\n", params.model.c_str());
    parakeet_context * ctx = parakeet_init_from_file_with_params(params.model.c_str(), ctx_params);
    if (ctx == nullptr) {
        fprintf(stderr, "error: failed to load Parakeet model from '%s'\n", params.model.c_str());
        return 1;
    }
    fprintf(stderr, "system_info: n_threads = %d / %d | %s\n",
            params.n_threads, (int) std::thread::hardware_concurrency(), parakeet_print_system_info());

    std::mutex inference_mutex;
    httplib::Server svr;
    svr.set_default_headers({{"Server", "parakeet-server"}});

    svr.Get("/health", [](const httplib::Request &, httplib::Response & res) {
        // The model is loaded before the server starts listening.
        res.set_content(R"({"status":"ok"})", "application/json");
    });

    svr.Post("/inference", [&](const httplib::Request & req, httplib::Response & res) {
        if (!req.has_file("file")) {
            send_error(res, 400, "no 'file' field in the request");
            return;
        }
        const auto audio = req.get_file_value("file");

        std::vector<float> pcmf32;
        std::vector<std::vector<float>> pcmf32s;
        if (!read_audio_data(audio.content.data(), audio.content.size(), pcmf32, pcmf32s, false)) {
            send_error(res, 400, "failed to read audio data");
            return;
        }

        std::string text;
        if (!pcmf32.empty()) {
            std::lock_guard<std::mutex> lock(inference_mutex);
            parakeet_full_params full_params = parakeet_full_default_params(PARAKEET_SAMPLING_GREEDY);
            full_params.n_threads = params.n_threads;
            if (parakeet_full(ctx, full_params, pcmf32.data(), (int) pcmf32.size()) != 0) {
                send_error(res, 500, "failed to process audio");
                return;
            }
            const int n_segments = parakeet_full_n_segments(ctx);
            for (int i = 0; i < n_segments; i++) {
                const std::string segment = trim(parakeet_full_get_segment_text(ctx, i));
                if (segment.empty()) continue;
                if (!text.empty()) text += ' ';
                text += segment;
            }
        }
        res.set_content(json{{"text", text}}.dump(), "application/json");
    });

    svr.set_exception_handler([](const httplib::Request &, httplib::Response & res, std::exception_ptr ep) {
        std::string message = "internal error";
        try { std::rethrow_exception(ep); }
        catch (const std::exception & e) { message = e.what(); }
        catch (...) {}
        send_error(res, 500, message);
    });

    if (!svr.bind_to_port(params.host, params.port)) {
        fprintf(stderr, "error: could not bind to %s:%d\n", params.host.c_str(), params.port);
        parakeet_free(ctx);
        return 1;
    }
    fprintf(stderr, "parakeet-server listening at http://%s:%d\n", params.host.c_str(), params.port);
    svr.listen_after_bind();

    parakeet_free(ctx);
    return 0;
}
