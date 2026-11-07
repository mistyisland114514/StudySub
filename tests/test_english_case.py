from studysub.english_case import restore_english_case


def test_restores_sentence_initials_and_english_pronoun() -> None:
    assert restore_english_case("WE FOUND IT. I THINK IT WORKS!") == "We found it. I think it works!"


def test_restores_common_acronyms_and_known_names() -> None:
    assert restore_english_case("NASA USES AI AND APIS. CHATGPT RUNS ON GPU.") == (
        "NASA uses AI and APIs. ChatGPT runs on GPU."
    )


def test_keeps_non_english_text_and_handles_unpunctuated_input() -> None:
    assert restore_english_case("你好 WORLD") == "你好 world"
