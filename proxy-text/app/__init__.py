"""NODE-LLM proxy (proxy-text).

Samodzielny mikroserwis HTTP, który stoi POMIĘDZY serwerem modelu LLM
(llama.cpp / LM Studio z API zgodnym z OpenAI) a usługą główną C# (NODE-MAIN).
Udostępnia ten sam interfejs zgodny z OpenAI oraz warstwę bezpieczeństwa MODE
i pomocniczy endpoint podsumowań.
"""

__version__ = "0.1.0"
