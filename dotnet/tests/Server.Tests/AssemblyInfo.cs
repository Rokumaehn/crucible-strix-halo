using Xunit;

// The whole assembly runs sequentially. Two reasons:
//   * Tokenizers.DotNet's native tokenizer_initialize is not thread-safe; concurrent construction
//     from separate test classes faults the process (0xC0000005).
//   * The engine backend tests drive the fake engines through process-global FAKE_* environment
//     variables, which parallel test classes would clobber.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
