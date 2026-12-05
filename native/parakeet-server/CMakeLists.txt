# Built inside the whisper.cpp tree: scripts/build_whisper.sh copies this directory to
# examples/parakeet-server and adds it with add_subdirectory, so it can reuse whisper.cpp's
# vendored httplib.h (examples/server) and json.hpp (json_cpp).
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(TARGET parakeet-server)
add_executable(${TARGET} parakeet-server.cpp)

include(DefaultTargetOptions)

target_include_directories(${TARGET} PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/../server)
target_link_libraries(${TARGET} PRIVATE common json_cpp parakeet ${CMAKE_THREAD_LIBS_INIT})

install(TARGETS ${TARGET} RUNTIME)
