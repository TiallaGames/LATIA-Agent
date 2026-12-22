import copy
import unittest
from strata_structured import prepare, validate, SchemaError, generation_payload, stream_frames

SCHEMA={'type':'json_schema','json_schema':{'name':'answer','strict':True,'schema':{'type':'object','properties':{'count':{'type':'integer','const':3}},'required':['count'],'additionalProperties':False}}}

def result(text,finish='stop'):
    return {'id':'test','model':'strata','choices':[{'message':{'role':'assistant','content':text},'finish_reason':finish}]}


class StructuredTests(unittest.TestCase):
    def setUp(self):self.validator=prepare({'response_format':SCHEMA})

    def test_rejects_wrong_wrappers_types_and_extras(self):
        for text in ['{"JSON":{"count":3}}','{"count":"3"}','{"count":4}','{"count":3,"extra":true}','{}']:
            with self.subTest(text=text),self.assertRaises(SchemaError):validate(result(text),self.validator)

    def test_rejects_partial_duplicate_nonfinite_and_trailing_text(self):
        for text in ['{"count":3,"count":3}','{"count":NaN}','{"count":3} trailing','```json\n{"count":3}\n```']:
            with self.subTest(text=text),self.assertRaises(ValueError):validate(result(text),self.validator)
        with self.assertRaises(SchemaError):validate(result('{"count":3}','length'),self.validator)

    def test_valid_answer_is_not_rewritten(self):
        answer=result('{ "count" : 3 }')
        self.assertIs(validate(answer,self.validator),answer)

    def test_local_refs_resolve_and_remote_refs_are_rejected(self):
        spec=copy.deepcopy(SCHEMA)
        spec['json_schema']['schema']={'$defs':{'value':{'const':3}},'type':'object','properties':{'count':{'$ref':'#/$defs/value'}},'required':['count']}
        validate(result('{"count":3}'),prepare({'response_format':spec}))
        spec['json_schema']['schema']['properties']['count']={'$ref':'https://example.invalid/schema'}
        with self.assertRaises(SchemaError):prepare({'response_format':spec})

    def test_tools_remain_tools_and_stream_indices_are_preserved(self):
        answer=result(None,'tool_calls');answer['choices'][0]['message']['tool_calls']=[{'id':'t','type':'function','function':{'name':'lookup','arguments':'{}'}}]
        validate(answer,self.validator)
        frames=list(stream_frames(answer))
        self.assertEqual(frames[0]['choices'][0]['delta']['tool_calls'][0]['index'],0)
        self.assertEqual(frames[-1]['choices'][0]['finish_reason'],'tool_calls')

    def test_retry_preserves_user_input_and_does_not_mutate_original(self):
        request={'messages':[{'role':'system','content':'Original policy'},{'role':'user','content':'Original input'}],'response_format':SCHEMA,'stream':True,'max_tokens':256}
        saved=copy.deepcopy(request)
        retry=generation_payload(request,True)
        self.assertEqual(request,saved)
        self.assertFalse(retry['stream']);self.assertEqual(retry['max_tokens'],256)
        self.assertEqual(retry['messages'][-1],request['messages'][-1])
        self.assertIn('Original policy',retry['messages'][0]['content'])


if __name__=='__main__':unittest.main()
