import unittest

from acceptance_text_gate import EXPECTED_SENTENCES, check_session_records


class AcceptanceTextGateTests(unittest.TestCase):
    def test_complete_sentences_allow_case_punctuation_and_spacing_variation(self):
        records = [
            {"SourceOriginal": "a NEURAL network learns patterns from training data", "TranslationOriginal": "神经网络从训练数据中学习模式"},
            {"SourceOriginal": "THE derivative describes how a function changes!", "TranslationOriginal": "导数描述函数如何变化"},
            {"SourceOriginal": "In this experiment, only the selected application should be recognized.", "TranslationOriginal": "在此实验中，只识别选定的应用程序"},
        ]
        result = check_session_records(records)
        self.assertEqual(len(EXPECTED_SENTENCES), 3)
        self.assertEqual(result["sentenceComplete"], [True, True, True])
        self.assertTrue(result["sourceComplete"])
        self.assertTrue(result["allTranslated"])

    def test_missing_sentence_prefix_fails_complete_source_gate(self):
        records = [
            {"SourceOriginal": "neural network learns patterns from training data.", "TranslationOriginal": "神经网络从训练数据中学习模式"},
            {"SourceOriginal": "The derivative describes how a function changes.", "TranslationOriginal": "导数描述函数如何变化"},
            {"SourceOriginal": "In this experiment, only the selected application should be recognized.", "TranslationOriginal": "在此实验中，只识别选定的应用程序"},
        ]
        result = check_session_records(records)
        self.assertFalse(result["sentenceComplete"][0])
        self.assertFalse(result["sourceComplete"])


if __name__ == "__main__":
    unittest.main()
