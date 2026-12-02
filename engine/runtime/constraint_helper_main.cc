// The grammar compile helper program (constraint_helper.h). On Linux the engine library holds its image and starts
// it; the program itself holds no image. On Windows it is a deployed exe (crucible_grammar_helper.exe) that the engine
// launches once per compile as `--compile <vocab-file>`.
#include "constraint_helper.h"
#include <cstring>

namespace crucible {
std::span<const unsigned char> ConstraintHelperImage() { return {}; }
}  // namespace crucible

#ifdef _WIN32
int main(int argc, char** argv) {
  if (argc >= 3 && std::strcmp(argv[1], "--compile") == 0) return crucible::ConstraintHelperCompileWorker(argv[2]);
  return 2;  // the engine always launches a worker as: crucible_grammar_helper.exe --compile <vocab-file>
}
#else
int main() { return crucible::ConstraintHelperMain(0); }
#endif
