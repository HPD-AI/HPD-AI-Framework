# Makes the tiny GPT-2 of this folder and the scores Hugging Face transformers gives for it.
#   pip install torch transformers safetensors && python make.py
import json, pathlib, torch
from transformers import GPT2Config, GPT2LMHeadModel

here = pathlib.Path(__file__).parent
torch.manual_seed(0)
config = GPT2Config(vocab_size=64, n_positions=32, n_embd=16, n_layer=2, n_head=4, initializer_range=0.2)
model = GPT2LMHeadModel(config).eval()
model.save_pretrained(here)
(here / "generation_config.json").unlink(missing_ok=True)

ids = [[5, 1, 9, 33, 2, 60, 7, 7]]
with torch.no_grad():
    scores = model(torch.tensor(ids)).logits[0].flatten().tolist()
    greedy = model.generate(torch.tensor(ids), max_new_tokens=8, do_sample=False, pad_token_id=0)[0, len(ids[0]):].tolist()
(here / "expected.json").write_text(json.dumps({"ids": ids[0], "scores": [round(s, 6) for s in scores], "greedy": greedy}))
